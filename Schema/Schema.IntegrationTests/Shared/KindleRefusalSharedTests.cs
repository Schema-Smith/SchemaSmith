// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace Schema.IntegrationTests.Shared;

/// <summary>
/// An account with read rights and EXECUTE, against helpers some other SchemaSmith version installed: it cannot replace
/// them. It was told so by whichever statement failed first, a raw engine error, and SchemaTongs called it an unexpected
/// failure with a stack trace. It is now told once what was being done, the engine's words and the grant, and the helpers
/// and their stamp are left as they were.
/// </summary>
public abstract class KindleRefusalSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string ConfigPrefix { get; }

    private const string Account = "ss_kindle_reader";
    private const string StaleStamp = "an-older-schemasmith-version";
    private readonly string _password = "Kr!" + Guid.NewGuid().ToString("N")[..20];
    private string _db = "";
    private bool MySqlFamily => Platform.GetBasePlatform() == Platform.MySQL;

    private string Connection(string database, string user = null, string password = null)
    {
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        return ConnectionString.Build(Platform, config[$"{ConfigPrefix}:Server"], database, user ?? config[$"{ConfigPrefix}:User"],
            password ?? config[$"{ConfigPrefix}:Password"], config[$"{ConfigPrefix}:Port"], ConnectionString.ReadProperties(config, $"{ConfigPrefix}:ConnectionProperties"));
    }

    private string Server => Connection(Platform.GetBasePlatform() switch { Platform.SqlServer => "master", Platform.PostgreSQL => "postgres", _ => "mysql" });

    private void Run(string connectionString, string sql)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private IDbConnection Open(string connectionString)
    {
        var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(connectionString);
        conn.Open();
        return conn;
    }

    private void DropAccount()
    {
        switch (Platform.GetBasePlatform())
        {
            case Platform.SqlServer:
                Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
                Run(Server, $"IF SUSER_ID('{Account}') IS NOT NULL DROP LOGIN [{Account}]");
                break;
            case Platform.PostgreSQL:
                Npgsql.NpgsqlConnection.ClearAllPools();
                Run(Server, $"DO $$ BEGIN IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{Account}') THEN EXECUTE 'DROP ROLE {Account}'; END IF; END $$");
                break;
            default:
                Run(Server, $"DROP USER IF EXISTS '{Account}'@'%'");
                break;
        }
    }

    [SetUp]
    public void CreateTheDatabase()
    {
        _db = $"probe_kr_{Guid.NewGuid():N}"[..22];
        DropAccount();
        Run(Server, MySqlFamily ? $"CREATE DATABASE `{_db}`" : $"CREATE DATABASE \"{_db}\"".Replace("\"", Platform == Platform.SqlServer ? "" : "\""));
        // The helpers as another version left them: kindled, then stamped with a value this build does not write.
        using (var admin = Open(Connection(_db)))
        using (var command = admin.CreateCommand())
        {
            ForgeKindler.KindleTheForge(command, Platform);
            ForgeKindler.WriteStamp(command, Platform, StaleStamp);
        }
        switch (Platform.GetBasePlatform())
        {
            case Platform.SqlServer:
                Run(Server, $"CREATE LOGIN [{Account}] WITH PASSWORD = '{_password}', CHECK_POLICY = OFF");
                Run(Connection(_db), $"CREATE USER [{Account}] FOR LOGIN [{Account}]; ALTER ROLE db_datareader ADD MEMBER [{Account}]; GRANT EXECUTE, VIEW DEFINITION TO [{Account}];");
                break;
            case Platform.PostgreSQL:
                Run(Server, $"CREATE ROLE {Account} LOGIN PASSWORD '{_password}'");
                Run(Connection(_db), $"""
                    GRANT CONNECT ON DATABASE "{_db}" TO {Account};
                    GRANT USAGE ON SCHEMA "SchemaSmith" TO {Account};
                    GRANT SELECT ON ALL TABLES IN SCHEMA "SchemaSmith" TO {Account};
                    GRANT EXECUTE ON ALL FUNCTIONS IN SCHEMA "SchemaSmith" TO {Account};
                    GRANT EXECUTE ON ALL PROCEDURES IN SCHEMA "SchemaSmith" TO {Account};
                    """);
                break;
            default:
                Run(Server, $"CREATE USER '{Account}'@'%' IDENTIFIED BY '{_password}'");
                Run(Server, $"GRANT SELECT, SHOW VIEW, TRIGGER, EVENT, EXECUTE ON `{_db}`.* TO '{Account}'@'%'");
                break;
        }
    }

    [TearDown]
    public void DropTheDatabase()
    {
        // The database first: a PostgreSQL role cannot be dropped while it holds rights in one.
        switch (Platform.GetBasePlatform())
        {
            case Platform.SqlServer:
                Run(Server, $"IF DB_ID(N'{_db}') IS NOT NULL BEGIN ALTER DATABASE [{_db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_db}]; END");
                break;
            case Platform.PostgreSQL:
                // WITH (FORCE) arrived in PostgreSQL 13; ending the sessions first works on 12, the floor, too.
                Run(Server, $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{_db}' AND pid <> pg_backend_pid()");
                Run(Server, $"DROP DATABASE IF EXISTS \"{_db}\"");
                break;
            default:
                Run(Server, $"DROP DATABASE IF EXISTS `{_db}`");
                break;
        }
        DropAccount();
    }

    // Without SELECT on SchemaSmith's tables the account cannot even read whether the helpers are current.
    [Test]
    public void AnAccountThatCannotReadTheStamp_IsToldSo_AndWhatItNeeds()
    {
        switch (Platform.GetBasePlatform())
        {
            case Platform.SqlServer: Run(Connection(_db), $"ALTER ROLE db_datareader DROP MEMBER [{Account}]"); break;
            case Platform.PostgreSQL: Run(Connection(_db), $"REVOKE SELECT ON ALL TABLES IN SCHEMA \"SchemaSmith\" FROM {Account}"); break;
            default: Run(Server, $"REVOKE SELECT ON `{_db}`.* FROM '{Account}'@'%'"); break;
        }
        using var reader = Open(Connection(_db, Account, _password));
        using var command = reader.CreateCommand();

        var refused = Assert.Throws<KindleRefusedException>(() => ForgeKindler.KindleTheForge(command, Platform));

        Assert.That(refused!.Message, Does.StartWith($"SchemaSmith reads its helper routines' stamp in {_db} before it uses them, and this account could not: ")
            .And.Contains("Grant this account SELECT on SchemaSmith's tables there and EXECUTE on its routines"));
    }

    // An account holding only EXECUTE: the catalog may hide the stamp table from it altogether. That must still read as
    // "could not read the stamp", never as "there are no helpers yet".
    [Test]
    public void AnAccountTheStampTableIsHiddenFrom_IsToldItCouldNotReadTheStamp_NotThatThereIsNone()
    {
        switch (Platform.GetBasePlatform())
        {
            case Platform.SqlServer:
                Run(Connection(_db), $"ALTER ROLE db_datareader DROP MEMBER [{Account}]; REVOKE VIEW DEFINITION TO [{Account}];");
                break;
            case Platform.PostgreSQL:
                Run(Connection(_db), $"REVOKE SELECT ON ALL TABLES IN SCHEMA \"SchemaSmith\" FROM {Account}; REVOKE USAGE ON SCHEMA \"SchemaSmith\" FROM {Account}; GRANT USAGE ON SCHEMA \"SchemaSmith\" TO {Account};");
                break;
            default:
                Run(Server, $"REVOKE ALL PRIVILEGES ON `{_db}`.* FROM '{Account}'@'%'");
                Run(Server, $"GRANT EXECUTE ON `{_db}`.* TO '{Account}'@'%'");
                break;
        }
        using var reader = Open(Connection(_db, Account, _password));
        using var command = reader.CreateCommand();

        var refused = Assert.Throws<KindleRefusedException>(() => ForgeKindler.KindleTheForge(command, Platform));

        Assert.That(refused!.Message, Does.StartWith($"SchemaSmith reads its helper routines' stamp in {_db} before it uses them, and this account could not: "));
    }

    // A database no run has set up, and an account that may read but not create: the first install is refused in the same
    // one message, saying there are no helpers yet.
    [Test]
    public void AnAccountThatCannotInstallTheHelpersOnAFreshDatabase_IsToldWhatAndWhy()
    {
        var fresh = _db + "f";
        Run(Server, MySqlFamily ? $"CREATE DATABASE `{fresh}`" : Platform == Platform.SqlServer ? $"CREATE DATABASE [{fresh}]" : $"CREATE DATABASE \"{fresh}\"");
        try
        {
            switch (Platform.GetBasePlatform())
            {
                case Platform.SqlServer:
                    Run(Connection(fresh), $"CREATE USER [{Account}] FOR LOGIN [{Account}]; ALTER ROLE db_datareader ADD MEMBER [{Account}]; GRANT EXECUTE, VIEW DEFINITION TO [{Account}];");
                    break;
                case Platform.PostgreSQL:
                    Run(Connection(fresh), $"REVOKE CREATE ON DATABASE \"{fresh}\" FROM PUBLIC; REVOKE CREATE ON SCHEMA public FROM PUBLIC; GRANT CONNECT ON DATABASE \"{fresh}\" TO {Account};");
                    break;
                default:
                    Run(Server, $"GRANT SELECT, SHOW VIEW, TRIGGER, EVENT, EXECUTE ON `{fresh}`.* TO '{Account}'@'%'");
                    break;
            }
            using var reader = Open(Connection(fresh, Account, _password));
            using var command = reader.CreateCommand();

            var refused = Assert.Throws<KindleRefusedException>(() => ForgeKindler.KindleTheForge(command, Platform));

            Assert.Multiple(() =>
            {
                Assert.That(refused!.Message, Does.StartWith($"SchemaSmith installs its helper routines in {fresh} before it uses them, and it has none yet; this account could not do that: "));
                Assert.That(refused.Message, Does.Contain(KindleRefusedException.Grant(Platform)));
            });
        }
        finally
        {
            if (Platform == Platform.PostgreSQL) Npgsql.NpgsqlConnection.ClearAllPools();
            // WITH (FORCE) arrived in PostgreSQL 13; ending the sessions first works on 12, the floor, too.
            if (Platform.GetBasePlatform() == Platform.PostgreSQL)
                Run(Server, $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{fresh}' AND pid <> pg_backend_pid()");
            Run(Server, Platform.GetBasePlatform() switch
            {
                Platform.SqlServer => $"IF DB_ID(N'{fresh}') IS NOT NULL BEGIN ALTER DATABASE [{fresh}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{fresh}]; END",
                Platform.PostgreSQL => $"DROP DATABASE IF EXISTS \"{fresh}\"",
                _ => $"DROP DATABASE IF EXISTS `{fresh}`",
            });
            if (MySqlFamily) Run(Server, $"REVOKE ALL PRIVILEGES ON `{fresh}`.* FROM '{Account}'@'%'");
        }
    }

    [Test]
    public void AnAccountThatCannotReplaceOlderHelpers_IsToldWhatAndWhy_AndTheHelpersAreLeftAsTheyWere()
    {
        using var reader = Open(Connection(_db, Account, _password));
        using var command = reader.CreateCommand();

        var refused = Assert.Throws<KindleRefusedException>(() => ForgeKindler.KindleTheForge(command, Platform));

        using var admin = Open(Connection(_db));
        using var check = admin.CreateCommand();
        Assert.Multiple(() =>
        {
            Assert.That(refused!.Message, Does.StartWith($"SchemaSmith installs its helper routines in {_db} before it uses them, and the ones there were installed by another SchemaSmith version"));
            Assert.That(refused.Message, Does.Contain("this account could not do that: ").And.Contains(KindleRefusedException.Grant(Platform))
                .And.Contains($"See \"{KindleRefusedException.SectionName}\" in the SchemaQuench reference."));
            Assert.That(ForgeKindler.ReadStamp(check, Platform), Is.EqualTo(StaleStamp), "the stamp is as it was");
            Assert.That(ForgeKindler.MissingHelperCount(check, Platform, IngestEncoding.Json), Is.Zero, "every helper is still there");
        });
    }
}
