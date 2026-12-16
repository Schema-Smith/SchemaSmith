// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Data;
using Npgsql;
using NUnit.Framework;
using Schema.Domain;
using SchemaTongs.IntegrationTests.Shared;

namespace SchemaTongs.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
[Category("Integration")]
[TestFixture]
public class HeldTableLockExtractionTests : HeldTableLockExtractionSharedTests
{
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string AdminDatabase => "postgres";
    protected override string CreateTables => "CREATE TABLE public.a (id INT PRIMARY KEY, v VARCHAR(20)); CREATE TABLE public.busy_t (id INT PRIMARY KEY, w INT);";
    protected override string HoldTheTable => "LOCK TABLE public.busy_t IN ACCESS EXCLUSIVE MODE";

    // PostgreSQL 12, the floor, has no DROP DATABASE ... WITH (FORCE).
    protected override void DropDatabase(IDbConnection admin, string database)
    {
        NpgsqlConnection.ClearAllPools();
        using var command = admin.CreateCommand();
        command.CommandText = $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{database}' AND pid <> pg_backend_pid()";
        command.ExecuteNonQuery();
        command.CommandText = $"DROP DATABASE IF EXISTS {database}";
        command.ExecuteNonQuery();
    }
}
