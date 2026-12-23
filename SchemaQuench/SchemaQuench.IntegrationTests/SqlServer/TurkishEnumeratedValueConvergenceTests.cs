// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// Every convergence case, again in a database whose collation upper-cases i to a dotted I (Turkish_100_CS_AS). A value
/// the deploy upper-cases under the database collation fails or churns here and nowhere else.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class TurkishEnumeratedValueConvergenceTests : EnumeratedValueConvergenceTests
{
    private readonly string _database = "turkish_" + Guid.NewGuid().ToString("N")[..10];

    protected override string MainDb => _database;

    protected override void BeforeConnecting() => RunOnMaster($"CREATE DATABASE [{_database}] COLLATE Turkish_100_CS_AS");

    [OneTimeTearDown]
    public void DropTheDatabase()
    {
        using var connection = new Microsoft.Data.SqlClient.SqlConnection(TestConnection("master"));
        connection.Open();
        using var command = connection.CreateCommand();
        Schema.IntegrationTests.SqlServer.TestDatabaseDrop.Drop(command, _database);
    }

    private void RunOnMaster(string sql)
    {
        using var connection = new Microsoft.Data.SqlClient.SqlConnection(TestConnection("master"));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 300;
        command.ExecuteNonQuery();
    }
}
