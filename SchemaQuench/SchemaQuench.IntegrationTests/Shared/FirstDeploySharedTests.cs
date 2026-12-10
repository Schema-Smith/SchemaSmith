// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A first deploy, to a database SchemaSmith has never kindled, logs no ERROR line. The run read the change audit's
/// highest Id before kindling, and SQL Server reported the missing table as an error message the run logged, at exit 0:
/// every new user's first deploy said ERROR although nothing failed.
/// </summary>
public abstract class FirstDeploySharedTests : ObjectScriptDeployFixture
{
    private readonly string _database = "firstdeploy_" + Guid.NewGuid().ToString("N")[..10];

    protected override string MainDb => _database;
    protected override string ProductName => "FirstDeploy";
    private bool MySqlFamily => Platform.GetBasePlatform() == Platform.MySQL;
    private string ServerDatabase => Platform.GetBasePlatform() switch
    {
        Platform.SqlServer => "master",
        Platform.PostgreSQL => "postgres",
        _ => "mysql",
    };
    protected override string MainConnectionString => TestConnection(ServerDatabase);

    private void OnServer(string sql)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(TestConnection(ServerDatabase));
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    protected override void BeforeConnecting() => OnServer(MySqlFamily ? $"CREATE DATABASE `{_database}`" : $"CREATE DATABASE \"{_database}\"");

    [OneTimeTearDown]
    public void DropTheDatabase()
    {
        Connection?.Close();
        switch (Platform.GetBasePlatform())
        {
            case Platform.SqlServer:
                Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
                OnServer($"IF DB_ID(N'{_database}') IS NOT NULL BEGIN ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_database}]; END");
                break;
            case Platform.PostgreSQL:
                Npgsql.NpgsqlConnection.ClearAllPools();
                // WITH (FORCE) arrived in PostgreSQL 13; ending the sessions first works on 12, the floor, too.
                OnServer($"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{_database}' AND pid <> pg_backend_pid()");
                OnServer($"DROP DATABASE IF EXISTS \"{_database}\"");
                break;
            default:
                OnServer($"DROP DATABASE IF EXISTS `{_database}`");
                break;
        }
    }

    [Test]
    public void AFirstDeployToAnEmptyDatabase_LogsNoErrorLine()
    {
        WritePackage("");
        var (file, json) = Platform.GetBasePlatform() switch
        {
            Platform.SqlServer => ("dbo.t.json", """{ "Schema": "[dbo]", "Name": "[t]", "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false } ] }"""),
            Platform.PostgreSQL => ("public.t.json", """{ "Schema": "public", "Name": "t", "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false } ] }"""),
            _ => ("t.json", """{ "Name": "t", "Columns": [ { "Name": "id", "DataType": "int", "Nullable": false } ] }"""),
        };
        WriteFile("Tables", file, json);

        var result = Deploy();

        Assert.That(result.Log.Where(l => l != null && l.StartsWith("ERROR", StringComparison.Ordinal)), Is.Empty,
            "a first deploy logged an error although nothing failed");
    }
}
