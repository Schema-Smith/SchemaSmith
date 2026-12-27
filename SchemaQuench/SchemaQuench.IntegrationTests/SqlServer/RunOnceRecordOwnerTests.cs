// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using Microsoft.Data.SqlClient;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>In a database whose collation ignores case and accents, where the names in question are one.</summary>
[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
public class RunOnceRecordOwnerTests : RunOnceRecordOwnerSharedTests
{
    private readonly string _database = "runonceowner_" + Guid.NewGuid().ToString("N")[..10];

    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => _database;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";

    protected override void BeforeConnecting() => OnMaster(c =>
    {
        c.CommandText = $"CREATE DATABASE [{_database}] COLLATE Latin1_General_CI_AI";
        c.ExecuteNonQuery();
    });

    [OneTimeTearDown]
    public void DropTheDatabase()
    {
        Connection.Close();
        OnMaster(c => Schema.IntegrationTests.SqlServer.TestDatabaseDrop.Drop(c, _database));
    }

    private void OnMaster(Action<SqlCommand> run)
    {
        using var connection = new SqlConnection(TestConnection("master"));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        run(command);
    }
}
