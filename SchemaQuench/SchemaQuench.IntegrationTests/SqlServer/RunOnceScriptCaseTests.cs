// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using Microsoft.Data.SqlClient;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>On the suite's main database, whose collation is case-sensitive: the record holds both of a pair.</summary>
[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
public class RunOnceScriptCaseTests : RunOnceScriptCaseSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override bool TheRecordKeepsCaseApart => true;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
}

/// <summary>In a database with SQL Server's default collation, which ignores case: the one most packages deploy to.</summary>
[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
public class RunOnceScriptCaseInsensitiveTests : RunOnceScriptCaseSharedTests
{
    private readonly string _database = "runoncecase_" + Guid.NewGuid().ToString("N")[..10];

    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => _database;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";

    protected override void BeforeConnecting() => OnMaster(c =>
    {
        c.CommandText = $"CREATE DATABASE [{_database}] COLLATE SQL_Latin1_General_CP1_CI_AS";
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
