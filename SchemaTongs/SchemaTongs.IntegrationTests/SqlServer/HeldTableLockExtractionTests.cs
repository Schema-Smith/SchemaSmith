// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Data;
using Microsoft.Data.SqlClient;
using NUnit.Framework;
using Schema.Domain;
using SchemaTongs.IntegrationTests.Shared;

namespace SchemaTongs.IntegrationTests.SqlServer;

[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
public class HeldTableLockExtractionTests : HeldTableLockExtractionSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    protected override string ConfigPrefix => "SqlServer";
    protected override string AdminDatabase => "master";
    protected override string CreateTables => "CREATE TABLE dbo.a (id INT PRIMARY KEY, v VARCHAR(20)); CREATE TABLE dbo.busy_t (id INT PRIMARY KEY, w INT);";
    protected override string HoldTheTable => "ALTER TABLE dbo.busy_t ADD z INT NULL";

    protected override void DropDatabase(IDbConnection admin, string database)
    {
        SqlConnection.ClearAllPools();
        using var command = admin.CreateCommand();
        command.CommandText = $"IF DB_ID('{database}') IS NOT NULL BEGIN ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]; END";
        command.ExecuteNonQuery();
    }
}
