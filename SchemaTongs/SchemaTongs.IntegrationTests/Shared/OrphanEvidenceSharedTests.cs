// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using log4net;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using NUnit.Framework;
using Schema.Configuration;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaTongs.IntegrationTests.Shared;

/// <summary>
/// The orphan modes that delete files and script DROPs act only on what the extraction could see. An object the login has
/// no right on, and every object of a package extracted from a database that holds none, keep their files.
/// </summary>
public abstract class OrphanEvidenceSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string ConfigPrefix { get; }

    private const string Tenant = "tenant_a";
    private const string Account = "ss_orphan_reader";
    private readonly string _password = "Oe1!" + Guid.NewGuid().ToString("N")[..20];
    private string _db = "", _emptyDb = "", _productPath = "";
    private IConfigurationRoot _config = null!;

    private bool MySqlFamily => Platform.GetBasePlatform() == Platform.MySQL;
    private string ServerDatabase => Platform switch { Platform.SqlServer => "master", Platform.PostgreSQL => "postgres", _ => "mysql" };

    private string Connection(string database) =>
        ConnectionString.Build(Platform, _config[$"{ConfigPrefix}:Server"], database, _config[$"{ConfigPrefix}:User"],
            _config[$"{ConfigPrefix}:Password"], _config[$"{ConfigPrefix}:Port"], ConnectionString.ReadProperties(_config, $"{ConfigPrefix}:ConnectionProperties"));

    private void Run(string database, params string[] statements)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(Connection(database));
        conn.Open();
        foreach (var sql in statements)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
    }

    [SetUp]
    public void Databases()
    {
        FactoryContainer.Clear();
        _config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        _db = $"probe_oe_{Guid.NewGuid():N}"[..22];
        _emptyDb = $"probe_oe_{Guid.NewGuid():N}"[..22];
        _productPath = Path.Join(Path.GetTempPath(), $"TongsOrphanEvidence_{Guid.NewGuid():N}");
        DropAccount();
        Run(ServerDatabase, $"CREATE DATABASE {_db}");
        Run(ServerDatabase, $"CREATE DATABASE {_emptyDb}");
    }

    [TearDown]
    public void DropThem()
    {
        foreach (var db in new[] { _db, _emptyDb })
        {
            if (Platform == Platform.SqlServer)
                global::Schema.IntegrationTests.SqlServer.TestDatabaseDrop.Drop(Connection(ServerDatabase), db);
            else
            {
                if (Platform == Platform.PostgreSQL)
                    Run(ServerDatabase, $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{db}' AND pid <> pg_backend_pid()");
                Run(ServerDatabase, $"DROP DATABASE IF EXISTS {db}");
            }
        }
        DropAccount();
        if (Directory.Exists(_productPath)) Directory.Delete(_productPath, true);
        FactoryContainer.Clear();
        LogFactory.Clear();
    }

    private void DropAccount()
    {
        if (Platform == Platform.SqlServer) Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
        if (Platform == Platform.PostgreSQL) Npgsql.NpgsqlConnection.ClearAllPools();
        if (MySqlFamily) MySqlConnector.MySqlConnection.ClearAllPools();
        Run(ServerDatabase, Platform switch
        {
            Platform.SqlServer => $"IF SUSER_ID('{Account}') IS NOT NULL DROP LOGIN [{Account}]",
            Platform.PostgreSQL => $"DROP ROLE IF EXISTS {Account}",
            _ => $"DROP USER IF EXISTS '{Account}'@'%'",
        });
    }

    // Each object in the tenant's schema for a schema template, else in the database's default schema.
    private string In(bool schemaTemplate, string name) => schemaTemplate ? $"{Tenant}.{name}" : name;

    private void Objects(bool schemaTemplate)
    {
        if (schemaTemplate) Run(_db, $"CREATE SCHEMA {Tenant}");
        Run(_db, $"CREATE TABLE {In(schemaTemplate, "seen")} (id INT NOT NULL PRIMARY KEY)",
            $"CREATE TABLE {In(schemaTemplate, "orders")} (id INT NOT NULL PRIMARY KEY)",
            $"CREATE VIEW {In(schemaTemplate, "order_list")} AS SELECT id FROM {In(schemaTemplate, "orders")}");
    }

    // Reads the seen table and runs the helpers; it has no right on the orders table or its view.
    private void TheAccount(bool schemaTemplate)
    {
        var seen = In(schemaTemplate, "seen");
        if (Platform == Platform.SqlServer)
        {
            Run(ServerDatabase, $"CREATE LOGIN [{Account}] WITH PASSWORD = '{_password}', CHECK_POLICY = OFF");
            Run(_db, $"CREATE USER [{Account}] FOR LOGIN [{Account}]; GRANT SELECT ON {seen} TO [{Account}]; GRANT EXECUTE, SELECT ON SCHEMA::SchemaSmith TO [{Account}];");
        }
        else if (Platform == Platform.PostgreSQL)
        {
            Run(ServerDatabase, $"CREATE ROLE {Account} LOGIN PASSWORD '{_password}'");
            if (schemaTemplate) Run(_db, $"GRANT USAGE ON SCHEMA {Tenant} TO {Account}");
            Run(_db, $"GRANT SELECT ON {seen} TO {Account}", $"GRANT USAGE ON SCHEMA \"SchemaSmith\" TO {Account}",
                $"GRANT SELECT ON ALL TABLES IN SCHEMA \"SchemaSmith\" TO {Account}", $"GRANT EXECUTE ON ALL FUNCTIONS IN SCHEMA \"SchemaSmith\" TO {Account}");
        }
        else
            Run(ServerDatabase, $"CREATE USER '{Account}'@'%' IDENTIFIED BY '{_password}'", $"GRANT SELECT ON {_db}.seen TO '{Account}'@'%'",
                $"GRANT EXECUTE ON {_db}.* TO '{Account}'@'%'", $"GRANT SELECT ON {_db}.SchemaSmith_KindleStamp TO '{Account}'@'%'");
    }

    private (List<string> Warnings, int ExitCode) Extract(string database, bool schemaTemplate, OrphanHandlingMode mode = OrphanHandlingMode.Detect, bool asAccount = false)
    {
        var warnings = new List<string>();
        var progress = Substitute.For<ILog>();
        progress.When(l => l.Warn(Arg.Any<object>())).Do(ci => warnings.Add(ci.ArgAt<object>(0)?.ToString() ?? ""));
        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Clear();
            LogFactory.Clear();
            var values = new Dictionary<string, string>
            {
                ["Source:Server"] = _config[$"{ConfigPrefix}:Server"] ?? "127.0.0.1",
                ["Source:Port"] = _config[$"{ConfigPrefix}:Port"],
                ["Source:User"] = asAccount ? Account : _config[$"{ConfigPrefix}:User"],
                ["Source:Password"] = asAccount ? _password : _config[$"{ConfigPrefix}:Password"],
                ["Source:Database"] = database,
                ["Product:Path"] = _productPath,
                ["Product:Name"] = "OrphanProduct",
                ["Template:Name"] = "Main",
                ["OrphanHandling:Mode"] = mode.ToString(),
                [SettingsKeys.ShouldCast.ValidateScripts] = "false",
            };
            if (schemaTemplate) values[SettingsKeys.Source.Schema] = Tenant;
            foreach (var kv in ConnectionString.ReadProperties(_config, $"{ConfigPrefix}:ConnectionProperties"))
                values[$"Source:ConnectionProperties:{kv.Key}"] = kv.Value;
            FactoryContainer.Register<IConfigurationRoot>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
            FactoryContainer.Register(Substitute.For<IEnvironment>());
            LogFactory.Register("ErrorLog", Substitute.For<ILog>());
            LogFactory.Register("ProgressLog", progress);
            var tongs = new global::SchemaTongs.SchemaTongs(Platform);
            tongs.CastTemplate();
            return (warnings, tongs.ExitCode);
        }
    }

    private string TemplatePath => Path.Join(_productPath, "Templates", "Main");

    private List<string> ObjectFiles() => Directory.GetFiles(TemplatePath, "*", SearchOption.AllDirectories)
        .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}Logs{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
        .Select(f => Path.GetRelativePath(TemplatePath, f)).Order(StringComparer.Ordinal).ToList();

    private string CleanupLines()
    {
        var logs = Path.Join(TemplatePath, "Logs");
        return Directory.Exists(logs)
            ? string.Join("\n", Directory.GetFiles(logs, "_OrphanCleanup_*.sql", SearchOption.AllDirectories).SelectMany(File.ReadAllLines))
            : "";
    }

    private void RequireSchemas(bool schemaTemplate)
    {
        if (schemaTemplate && MySqlFamily) Assert.Ignore("A schema template needs schemas inside a database, which this engine has not.");
    }

    [Test]
    public void ObjectsTheAccountHasNoRightOn_KeepTheirFiles_AndGetNoDrop(
        [Values] bool schemaTemplate, [Values(OrphanHandlingMode.DetectWithCleanupScripts, OrphanHandlingMode.DetectDeleteAndCleanup)] OrphanHandlingMode mode)
    {
        RequireSchemas(schemaTemplate);
        Objects(schemaTemplate);
        Extract(_db, schemaTemplate);
        var before = ObjectFiles();
        Assert.That(before.Count(f => f.Contains("order", StringComparison.Ordinal)), Is.EqualTo(2), "setup: the table and its view have files: " + string.Join(", ", before));
        TheAccount(schemaTemplate);

        var (warnings, exitCode) = Extract(_db, schemaTemplate, mode, asAccount: true);

        Assert.Multiple(() =>
        {
            Assert.That(ObjectFiles(), Is.EqualTo(before), "every object is still in the database, so every file stays; warnings: " + string.Join(" | ", warnings));
            Assert.That(CleanupLines(), Does.Not.Contain("DROP"), "no DROP for an object that is still there");
            Assert.That(warnings, Has.Some.Contains("orders"), "the kept table is named");
            Assert.That(exitCode, Is.EqualTo(1));
        });
    }

    [Test]
    public void AnEmptyDatabase_DeletesNoFile_ScriptsNoDrop_AndIsNamed(
        [Values] bool schemaTemplate, [Values(OrphanHandlingMode.DetectWithCleanupScripts, OrphanHandlingMode.DetectDeleteAndCleanup)] OrphanHandlingMode mode)
    {
        RequireSchemas(schemaTemplate);
        Objects(schemaTemplate);
        Extract(_db, schemaTemplate);
        var before = ObjectFiles();

        var (warnings, exitCode) = Extract(_emptyDb, schemaTemplate, mode);

        Assert.Multiple(() =>
        {
            Assert.That(before.Except(ObjectFiles()), Is.Empty, "no file of the package is deleted");
            Assert.That(CleanupLines(), Does.Not.Contain("DROP"), "no DROP for the objects of another database");
            Assert.That(warnings, Has.Some.Contains(_emptyDb).And.Contain("no object"), "warnings: " + string.Join(" | ", warnings));
            Assert.That(exitCode, Is.EqualTo(1), "nothing was extracted and the package was kept: the run is not clean");
        });
    }

    [Test]
    public void ADroppedObject_IsStillAnOrphan_ForAnAccountThatSeesEverything([Values] bool schemaTemplate)
    {
        RequireSchemas(schemaTemplate);
        Objects(schemaTemplate);
        Extract(_db, schemaTemplate);
        Run(_db, $"DROP VIEW {In(schemaTemplate, "order_list")}", $"DROP TABLE {In(schemaTemplate, "orders")}");

        var (warnings, exitCode) = Extract(_db, schemaTemplate, OrphanHandlingMode.DetectDeleteAndCleanup);

        Assert.Multiple(() =>
        {
            Assert.That(ObjectFiles(), Has.None.Contains("order"), "warnings: " + string.Join(" | ", warnings));
            Assert.That(ObjectFiles(), Has.Some.Contains("seen"));
            Assert.That(CleanupLines(), Does.Contain("DROP TABLE").And.Contain("orders"));
            Assert.That(exitCode, Is.Zero);
        });
    }

    [Test]
    public void ADroppedObject_IsStillAnOrphan_ForAnAccountThatSeesOnlyPartOfTheDatabase([Values] bool schemaTemplate)
    {
        if (MySqlFamily) Assert.Ignore("This engine answers 'denied' for a table that does not exist, so such an account cannot show it gone.");
        Objects(schemaTemplate);
        Extract(_db, schemaTemplate);
        TheAccount(schemaTemplate);
        Run(_db, $"DROP VIEW {In(schemaTemplate, "order_list")}", $"DROP TABLE {In(schemaTemplate, "orders")}");

        var (warnings, _) = Extract(_db, schemaTemplate, OrphanHandlingMode.DetectDeleteAndCleanup, asAccount: true);

        Assert.Multiple(() =>
        {
            Assert.That(ObjectFiles(), Has.None.Contains("order"), "the engine says they do not exist; warnings: " + string.Join(" | ", warnings));
            Assert.That(ObjectFiles(), Has.Some.Contains("seen"));
        });
    }

    [Test]
    public void TheCleanupScriptOfASchemaTemplate_LeavesAnotherSchemasObjectsOfTheSameName()
    {
        RequireSchemas(true);
        var body = Platform == Platform.SqlServer ? "() RETURNS INT AS BEGIN RETURN 1 END" : "() RETURNS INT LANGUAGE sql AS 'SELECT 1'";
        var defaultSchema = Platform == Platform.SqlServer ? "dbo" : "public";
        Objects(schemaTemplate: true);
        Run(_db, $"CREATE FUNCTION {Tenant}.tally{body}", $"CREATE FUNCTION {defaultSchema}.tally{body}");
        Extract(_db, schemaTemplate: true);
        Run(_db, $"DROP FUNCTION {Tenant}.tally", $"DROP VIEW {Tenant}.order_list", $"DROP TABLE {Tenant}.orders");
        Extract(_db, schemaTemplate: true, OrphanHandlingMode.DetectWithCleanupScripts);
        var drops = CleanupLines().Split('\n').Where(l => l.Contains("DROP", StringComparison.Ordinal)).ToArray();
        Assert.That(drops, Has.Some.Contains("tally").And.Some.Contains("orders"), "setup: both are scripted to be dropped");
        Run(_db, $"CREATE TABLE {defaultSchema}.orders (id INT NOT NULL PRIMARY KEY)");

        Run(_db, drops);

        Assert.Multiple(() =>
        {
            Assert.That(() => Run(_db, $"SELECT {defaultSchema}.tally()"), Throws.Nothing, $"{defaultSchema}.tally is not the template's; script: " + string.Join(" ", drops));
            Assert.That(() => Run(_db, $"SELECT id FROM {defaultSchema}.orders"), Throws.Nothing, $"{defaultSchema}.orders is not the template's; script: " + string.Join(" ", drops));
        });
    }
}
