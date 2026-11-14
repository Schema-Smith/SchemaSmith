// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

#nullable enable
using log4net;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Schema.DataAccess;
using Schema.Domain;
using Schema.IntegrationTests;
using Schema.Isolators;
using Schema.Utility;
using System;
using System.IO;
using System.Linq;

namespace SchemaQuench.IntegrationTests.Shared;

// #753: two templates of one product that put tables in the same database each dropped the other's tables as removed
// from the product, and the next template re-created them empty. A table belongs to the product while any of its
// templates declares it in that database.
public abstract class TemplatesSharingADatabaseSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string ProductPlatform { get; }
    protected abstract string AdminDatabase { get; }
    protected abstract string IdentificationScript { get; }
    protected abstract string TableFileName(string table);
    protected abstract string TableJson(string table);
    protected abstract string Qualified(string table);
    protected abstract string CreateDatabaseSql(string db);
    protected abstract string DropDatabaseSql(string db);

    private readonly ILog _errorLog = Substitute.For<ILog>();
    private readonly ILog _progressLog = Substitute.For<ILog>();
    private readonly IEnvironment _environment = Substitute.For<IEnvironment>();

    protected string ProductName => $"SharedDb{ProductPlatform}";
    protected string Db { get; private set; } = "";
    private string _root = "";

    [SetUp]
    public void CreateDatabase()
    {
        Db = $"shareddb_{Guid.NewGuid():N}"[..20];
        _root = Path.Join(Path.GetTempPath(), $"SharedDb_{Guid.NewGuid():N}");
        Exec(AdminDatabase, CreateDatabaseSql(Db));
    }

    [TearDown]
    public void DropDatabase()
    {
        // One statement per call: PostgreSQL refuses DROP DATABASE inside a multi-statement batch.
        try { foreach (var sql in DropDatabaseSql(Db).Split(";\n")) Exec(AdminDatabase, sql); }
        finally { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
    }

    [Test]
    public void ATableMovedToAnotherTemplate_KeepsItsRows_AndNeitherTemplateDropsTheOthersTables()
    {
        Deploy("v1", ("Main", ["p_a", "p_b"]));
        AddRow("p_a");
        AddRow("p_b");

        Deploy("v2", ("Main", ["p_a"]), ("Tenant", ["p_b"]));
        Assert.Multiple(() =>
        {
            Assert.That(Rows("p_b"), Is.EqualTo(1), "the moved table keeps its row");
            Assert.That(Rows("p_a"), Is.EqualTo(1), "the table that stayed keeps its row");
        });

        Deploy("v2", ("Main", ["p_a"]), ("Tenant", ["p_b"]));
        Assert.Multiple(() =>
        {
            Assert.That(Rows("p_b"), Is.EqualTo(1), "a later deploy leaves the moved table alone");
            Assert.That(Rows("p_a"), Is.EqualTo(1), "a later deploy leaves the other template's table alone");
        });
    }

    [Test]
    public void ATableNoTemplateDeclaresAnyMore_IsStillDropped()
    {
        Deploy("v1", ("Main", ["p_a"]), ("Tenant", ["p_b"]));

        Deploy("v2", ("Main", ["p_a"]), ("Tenant", []));

        Assert.Multiple(() =>
        {
            Assert.That(TableExists("p_b"), Is.False, "removed from every template, the table goes");
            Assert.That(TableExists("p_a"), Is.True);
        });
    }

    [Test]
    public void ARunScopedToOneTemplate_LeavesTheOtherTemplatesTables()
    {
        Deploy("v1", ("Main", ["p_a"]), ("Tenant", ["p_b"]));
        AddRow("p_b");

        Deploy("v1", templates: ["Main"], ("Main", ["p_a"]), ("Tenant", ["p_b"]));

        Assert.That(Rows("p_b"), Is.EqualTo(1), "a run that deploys only Main must not drop Tenant's table");
    }

    protected void Deploy(string version, params (string Template, string[] Tables)[] layout) => Deploy(version, [], layout);

    protected void Deploy(string version, string[] templates, params (string Template, string[] Tables)[] layout)
    {
        var package = Path.Join(_root, version);
        if (Directory.Exists(package)) Directory.Delete(package, true);
        foreach (var (template, tables) in layout)
        {
            var folder = Path.Join(package, "Templates", template, "Tables");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Join(package, "Templates", template, "Template.json"),
                $$"""{ "Name": "{{template}}", "DatabaseIdentificationScript": "{{IdentificationScript}}", "ScriptFolders": [] }""");
            foreach (var table in tables) File.WriteAllText(Path.Join(folder, TableFileName(table)), TableJson(table));
        }
        File.WriteAllText(Path.Join(package, "Product.json"),
            $$"""
            { "Name": "{{ProductName}}", "Platform": "{{ProductPlatform}}", "ValidationScript": "SELECT 1",
              "TemplateOrder": [{{string.Join(", ", layout.Select(l => $"\"{l.Template}\""))}}], "ScriptFolders": [],
              "ScriptTokens": { "ShareDB": "{{Db}}" } }
            """);

        lock (FactoryContainer.SharedLockObject)
        {
            _progressLog.ClearReceivedCalls();
            _errorLog.ClearReceivedCalls();
            _environment.ClearReceivedCalls();
            FactoryContainer.Register(_environment);
            LogFactory.Register("ErrorLog", _errorLog);
            LogFactory.Register("ProgressLog", _progressLog);
            Schema.Checkpointing.FileCheckpointManager.GetFromFactory().DeleteCheckpoints(ProductName);
            var config = FactoryContainer.Resolve<IConfigurationRoot>();
            TemplateTargetsTestSupport.ClearTargetFilters(config);
            for (var i = 0; i < templates.Length; i++) config[$"Target:Templates:{i}"] = templates[i];
            config["SchemaPackagePath"] = package;
            try
            {
                Program.Main([]);
                _environment.DidNotReceive().Exit(Arg.Is<int>(code => code != 0));
            }
            finally
            {
                TemplateTargetsTestSupport.ClearTargetFilters(config);
                config["SchemaPackagePath"] = string.Empty;
                LogFactory.Clear();
                FactoryContainer.Unregister<IEnvironment>();
            }
        }
    }

    protected void AddRow(string table) => Exec(Db, $"INSERT INTO {Qualified(table)} (id, code) VALUES (1, 'keep me')");

    protected int Rows(string table) => Convert.ToInt32(Scalar(Db, $"SELECT COUNT(*) FROM {Qualified(table)}"));

    // information_schema.tables is per database on SQL Server and PostgreSQL, and server-wide on the MySQL family.
    protected bool TableExists(string table) =>
        Convert.ToInt32(Scalar(Db, $"SELECT COUNT(*) FROM information_schema.tables WHERE table_name = '{table}' AND {DatabaseColumn} = '{Db}'")) > 0;

    protected abstract string DatabaseColumn { get; }

    protected object? Scalar(string database, string sql)
    {
        using var conn = Open(database);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    protected void Exec(string database, string sql)
    {
        using var conn = Open(database);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private System.Data.IDbConnection Open(string database)
    {
        var config = FactoryContainer.Resolve<IConfigurationRoot>();
        var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(ConnectionString.Build(Platform, config["Target:Server"], database,
            config["Target:User"], config["Target:Password"], config["Target:Port"], ConnectionString.ReadProperties(config, "Target:ConnectionProperties")));
        conn.Open();
        return conn;
    }
}
