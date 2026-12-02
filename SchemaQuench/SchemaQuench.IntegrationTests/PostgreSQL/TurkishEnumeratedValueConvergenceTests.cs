// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

/// <summary>
/// Every convergence case, again in a database whose rules upper-case i to a dotted I. A value the deploy upper-cases under
/// the database's own rules fails or churns there and nowhere else. ICU tr-TR runs wherever PostgreSQL is 15 or later.
/// </summary>
[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class TurkishIcuEnumeratedValueConvergenceTests : EnumeratedValueConvergenceTests
{
    private readonly string _database = "turkish_" + Guid.NewGuid().ToString("N")[..10];

    protected override string MainDb => _database;

    protected override void BeforeConnecting()
    {
        if (Convert.ToInt32(TurkishDatabase.Admin(TestConnection("postgres"), "SELECT current_setting('server_version_num')::int")) < 150000)
            Assert.Ignore("An ICU locale for one database needs PostgreSQL 15.");
        TurkishDatabase.Admin(TestConnection("postgres"), $"CREATE DATABASE {_database} TEMPLATE template0 LOCALE_PROVIDER icu ICU_LOCALE 'tr-TR' LOCALE 'C.UTF-8'");
    }

    [OneTimeTearDown]
    public void DropTheDatabase() => TurkishDatabase.Drop(TestConnection("postgres"), _database);
}

/// <summary>
/// The same, under the operating system's tr_TR.UTF-8 locale (libc), which every supported version takes. The stock images
/// carry no Turkish locale, so this runs on the disposable server (scripts/run-server-settings-legs.sh generates it there).
/// </summary>
[Category("DisposableServerPostgreSQL")]
[NonParallelizable]
public class TurkishLibcEnumeratedValueConvergenceTests : EnumeratedValueConvergenceTests
{
    private readonly string _database = "turkish_" + Guid.NewGuid().ToString("N")[..10];

    protected override string MainDb => _database;

    protected override void BeforeConnecting()
    {
        if (Environment.GetEnvironmentVariable("SCHEMASMITH_DISPOSABLE_SERVER") != "1")
            Assert.Ignore("Needs a server with the tr_TR.UTF-8 locale generated: scripts/run-server-settings-legs.sh.");
        TurkishDatabase.Admin(TestConnection("postgres"), $"CREATE DATABASE {_database} TEMPLATE template0 LC_COLLATE 'tr_TR.UTF-8' LC_CTYPE 'tr_TR.UTF-8'");
    }

    [OneTimeTearDown]
    public void DropTheDatabase()
    {
        if (Environment.GetEnvironmentVariable("SCHEMASMITH_DISPOSABLE_SERVER") == "1") TurkishDatabase.Drop(TestConnection("postgres"), _database);
    }
}

internal static class TurkishDatabase
{
    internal static object Admin(string connectionString, string sql)
    {
        using var admin = new Npgsql.NpgsqlConnection(connectionString);
        admin.Open();
        using var command = admin.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 300;
        return command.ExecuteScalar();
    }

    internal static void Drop(string connectionString, string database)
    {
        Npgsql.NpgsqlConnection.ClearAllPools();
        Admin(connectionString, $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{database}' AND pid <> pg_backend_pid()");
        Admin(connectionString, $"DROP DATABASE IF EXISTS {database}");
    }
}
