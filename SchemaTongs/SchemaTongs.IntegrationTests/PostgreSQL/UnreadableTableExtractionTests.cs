// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using log4net;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaTongs.IntegrationTests.PostgreSQL;

/// <summary>
/// A role that holds no privilege on a table, or one on only some of its columns, or cannot use its schema: information_schema
/// shows it none or some of the columns. A column-only table was written with the visible columns alone, silently, and
/// deploying that file would treat the rest as removed; a table with no privilege failed the run. Each is now left out with a
/// warning, its file in the package kept as it was, and the rest of the database extracts.
/// </summary>
[Category("PostgreSQL")]
[Category("Integration")]
[TestFixture]
[NonParallelizable]
public class UnreadableTableExtractionTests
{
    private const string Role = "ss_unreadable_reader";
    private readonly string _password = "Ur" + Guid.NewGuid().ToString("N")[..20];
    private string _db = "", _productPath = "";
    // Read once, before any extraction registers its own settings in the factory the helper reads.
    private IConfigurationRoot _config = null!;

    private string Connection(string database, string user = null, string password = null)
    {
        var config = _config;
        return ConnectionString.Build(Platform.PostgreSQL, config["PostgreSQL:Server"], database, user ?? config["PostgreSQL:User"],
            password ?? config["PostgreSQL:Password"], config["PostgreSQL:Port"], ConnectionString.ReadProperties(config, "PostgreSQL:ConnectionProperties"));
    }

    private static void Run(string connectionString, string sql)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private void DropRole()
    {
        Npgsql.NpgsqlConnection.ClearAllPools();
        Run(Connection("postgres"), $"DO $$ BEGIN IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{Role}') THEN EXECUTE 'DROP ROLE {Role}'; END IF; END $$");
    }

    [SetUp]
    public void CreateTheDatabase()
    {
        FactoryContainer.Clear();
        _config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        _db = $"probe_ur_{Guid.NewGuid():N}"[..22];
        _productPath = Path.Join(Path.GetTempPath(), $"TongsUnreadable_{Guid.NewGuid():N}");
        DropRole();
        Run(Connection("postgres"), $"CREATE DATABASE \"{_db}\"");
        Run(Connection(_db), """
            CREATE TABLE public.readable (id INT PRIMARY KEY, note VARCHAR(20));
            CREATE TABLE public.no_privilege (id INT PRIMARY KEY, note VARCHAR(20));
            CREATE TABLE public.some_columns (id INT PRIMARY KEY, note VARCHAR(20));
            CREATE SCHEMA unusable;
            CREATE TABLE unusable.inside (id INT PRIMARY KEY);
            """);
        // The helpers, installed by the test role, so the restricted role only reads.
        Extract(Connection(_db));
        Run(Connection("postgres"), $"CREATE ROLE {Role} LOGIN PASSWORD '{_password}'");
        Run(Connection(_db), $"""
            GRANT CONNECT ON DATABASE "{_db}" TO {Role};
            GRANT USAGE ON SCHEMA public, "SchemaSmith" TO {Role};
            GRANT SELECT ON ALL TABLES IN SCHEMA "SchemaSmith" TO {Role};
            GRANT EXECUTE ON ALL FUNCTIONS IN SCHEMA "SchemaSmith" TO {Role};
            GRANT EXECUTE ON ALL PROCEDURES IN SCHEMA "SchemaSmith" TO {Role};
            GRANT SELECT ON public.readable TO {Role};
            GRANT SELECT (id) ON public.some_columns TO {Role};
            GRANT SELECT ON unusable.inside TO {Role};
            """);
    }

    [TearDown]
    public void DropTheDatabase()
    {
        Npgsql.NpgsqlConnection.ClearAllPools();
        // WITH (FORCE) arrived in PostgreSQL 13; ending the sessions first works on 12, the floor, too.
        Run(Connection("postgres"), $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{_db}' AND pid <> pg_backend_pid()");
        Run(Connection("postgres"), $"DROP DATABASE IF EXISTS \"{_db}\"");
        DropRole();
        if (Directory.Exists(_productPath)) Directory.Delete(_productPath, true);
        FactoryContainer.Clear();
        LogFactory.Clear();
    }

    private (List<string> Warnings, List<string> Errors, int ExitCode) Extract(string connectionString, string user = null, string password = null)
    {
        var warnings = new List<string>();
        var errors = new List<string>();
        var progress = Substitute.For<ILog>();
        progress.When(l => l.Warn(Arg.Any<object>())).Do(ci => warnings.Add(ci.ArgAt<object>(0)?.ToString() ?? ""));
        progress.When(l => l.Error(Arg.Any<object>())).Do(ci => errors.Add(ci.ArgAt<object>(0)?.ToString() ?? ""));
        var root = _config;
        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Clear();
            LogFactory.Clear();
            var values = new Dictionary<string, string>
            {
                ["Source:Server"] = root["PostgreSQL:Server"] ?? "127.0.0.1",
                ["Source:Port"] = root["PostgreSQL:Port"],
                ["Source:User"] = user ?? root["PostgreSQL:User"],
                ["Source:Password"] = password ?? root["PostgreSQL:Password"],
                ["Source:Database"] = _db,
                ["Product:Path"] = _productPath,
                ["Product:Name"] = "UnreadableProduct",
                ["Template:Name"] = "Main",
                ["ShouldCast:Tables"] = "true",
            };
            foreach (var kind in new[] { "Views", "Functions", "Procedures", "TableTriggers", "Sequences", "ValidateScripts" })
                values[$"ShouldCast:{kind}"] = "false";
            foreach (var kv in ConnectionString.ReadProperties(root, "PostgreSQL:ConnectionProperties"))
                values[$"Source:ConnectionProperties:{kv.Key}"] = kv.Value;
            FactoryContainer.Register<IConfigurationRoot>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
            FactoryContainer.Register(Substitute.For<IEnvironment>());
            LogFactory.Register("ErrorLog", Substitute.For<ILog>());
            LogFactory.Register("ProgressLog", progress);
            var tongs = new global::SchemaTongs.SchemaTongs(Platform.PostgreSQL);
            tongs.CastTemplate();
            return (warnings, errors, tongs.ExitCode);
        }
    }

    private string TablesDir => Path.Join(_productPath, "Templates", "Main", "Tables");

    [Test]
    public void ATableTheRoleCannotFullyRead_IsLeftOutWithAWarning_ItsFileKept_AndTheRestExtracts()
    {
        // The files an earlier, fully privileged extraction wrote: the ones for unreadable tables must survive untouched.
        var someColumnsFile = Directory.GetFiles(TablesDir, "some_columns.json").Single();
        var before = File.ReadAllText(someColumnsFile);

        var (warnings, errors, exitCode) = Extract(Connection(_db, Role, _password), Role, _password);

        Assert.Multiple(() =>
        {
            Assert.That(errors, Is.Empty, "no table failed the run");
            foreach (var table in new[] { "public.no_privilege", "public.some_columns", "unusable.inside" })
                Assert.That(warnings, Has.Some.Contains($"{table} was not extracted: this account holds no privilege on it, or one on only some of its columns"),
                    $"{table}; warnings: {string.Join(" | ", warnings)}");
            Assert.That(exitCode, Is.EqualTo(1), "left out is a skip: the run exits 1, not 2");
            Assert.That(File.ReadAllText(someColumnsFile), Is.EqualTo(before), "the column-only table's file is not rewritten with the visible columns alone");
            Assert.That(File.ReadAllText(someColumnsFile), Does.Contain("\"note\""));
            Assert.That(Directory.GetFiles(TablesDir, "readable.json"), Has.Length.EqualTo(1), "the readable table extracts");
        });
    }
}
