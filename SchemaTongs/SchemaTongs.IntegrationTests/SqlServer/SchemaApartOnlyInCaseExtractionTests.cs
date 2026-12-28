// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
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

namespace SchemaTongs.IntegrationTests.SqlServer;

/// <summary>Extracting one schema of a database that keeps case apart, beside another whose name differs only in case.</summary>
[Category("SqlServer")]
[NonParallelizable]
public class SchemaApartOnlyInCaseExtractionTests
{
    private const string ProductName = "ApartInCaseProduct";
    private const string TemplateName = "Main";

    private string _db = "";
    private string _masterConnectionString = "";
    private string _tempProductPath = "";

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        var connProps = ConnectionString.ReadProperties(config, "SqlServer:ConnectionProperties");
        _masterConnectionString = ConnectionString.Build(Platform.SqlServer, config["SqlServer:Server"], "master",
            config["SqlServer:User"], config["SqlServer:Password"], config["SqlServer:Port"], connProps);
        _db = $"TongsCase_{Guid.NewGuid():N}"[..30];

        Master($"CREATE DATABASE [{_db}] COLLATE Latin1_General_100_CS_AS");

        OnDb(cmd =>
        {
            Run(cmd, "CREATE SCHEMA [Acme]");
            Run(cmd, "CREATE SCHEMA [acme]");
            Run(cmd, "CREATE TABLE [Acme].t (mine INT NOT NULL)");
            Run(cmd, "CREATE TABLE [Acme].only_mine (id INT NOT NULL)");
            Run(cmd, "CREATE TABLE [acme].t (theirs INT NOT NULL)");
            Run(cmd, "CREATE TABLE [acme].only_theirs (id INT NOT NULL)");
            Run(cmd, "CREATE VIEW [Acme].v AS SELECT a.mine, b.theirs FROM [Acme].t a CROSS JOIN [acme].t b");
            foreach (var (property, value) in new[] { ("productname", "the user''s own"), ("ProductName", "the tool''s") })
                Run(cmd, $"EXEC sp_addextendedproperty '{property}', '{value}', 'SCHEMA', 'Acme', 'VIEW', 'v'");
        });
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        try
        {
            using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_masterConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 300;
            Schema.IntegrationTests.SqlServer.TestDatabaseDrop.Drop(cmd, _db);
        }
        catch (DbException) { /* teardown must not mask an assertion */ }

        if (!string.IsNullOrEmpty(_tempProductPath) && Directory.Exists(_tempProductPath))
        {
            try { Directory.Delete(_tempProductPath, recursive: true); } catch (IOException) { /* best effort */ }
        }
        FactoryContainer.Clear();
        LogFactory.Clear();
    }

    private static void Run(IDbCommand cmd, string sql)
    {
        cmd.CommandText = sql;
        cmd.CommandTimeout = 300;
        cmd.ExecuteNonQuery();
    }

    private void Master(string sql)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_masterConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        Run(cmd, sql);
    }

    private void OnDb(Action<IDbCommand> act)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_masterConnectionString);
        conn.Open();
        conn.ChangeDatabase(_db);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        act(cmd);
    }

    private void Extract()
    {
        _tempProductPath = Path.Join(Path.GetTempPath(), $"TongsCase_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempProductPath);

        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Clear();
            LogFactory.Clear();
            FactoryContainer.Register<IConfigurationRoot>(BuildConfig());
            FactoryContainer.Register(Substitute.For<IEnvironment>());
            LogFactory.Register("ErrorLog", Substitute.For<ILog>());
            LogFactory.Register("ProgressLog", Substitute.For<ILog>());

            new global::SchemaTongs.SchemaTongs(Platform.SqlServer).CastTemplate();
        }
    }

    private string TemplateDir(string folder) =>
        Path.Join(_tempProductPath, "Templates", TemplateName, folder);

    // #978
    [Test]
    public void OnlyTheNamedSchemasObjects_AreExtracted_AndTheOthersAreStillNamedAsTheOthers()
    {
        Extract();

        var view = File.ReadAllText(Path.Join(TemplateDir("Views"), "v.sql"));
        Assert.Multiple(() =>
        {
            Assert.That(Directory.GetFiles(TemplateDir("Tables"), "*.json").Select(Path.GetFileName), Is.EquivalentTo(new[] { "only_mine.json", "t.json" }));
            Assert.That(File.ReadAllText(Path.Join(TemplateDir("Tables"), "t.json")), Does.Contain("mine").And.Not.Contain("theirs"));
            Assert.That(view, Does.Contain("[{{SchemaName}}].t a").And.Contain("[acme].t b"));
            Assert.That(view, Does.Contain("the user''s own").And.Not.Contain("the tool''s"), "only ProductName, spelled so, is SchemaSmith's own property");
        });
    }

    private IConfigurationRoot BuildConfig()
    {
        var root = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        var values = new Dictionary<string, string>
        {
            ["Source:Server"] = root["SqlServer:Server"],
            ["Source:Port"] = root["SqlServer:Port"],
            ["Source:User"] = root["SqlServer:User"],
            ["Source:Password"] = root["SqlServer:Password"],
            ["Source:Database"] = _db,
            ["Source:Schema"] = "Acme",
            ["Target:Server"] = root["SqlServer:Server"],
            ["Target:Port"] = root["SqlServer:Port"],
            ["Target:User"] = root["SqlServer:User"],
            ["Target:Password"] = root["SqlServer:Password"],
            ["ScriptTokens:MainDB"] = _db,
            ["Product:Path"] = _tempProductPath,
            ["Product:Name"] = ProductName,
            ["Template:Name"] = TemplateName,
            ["ShouldCast:Tables"] = "true",
            ["ShouldCast:Views"] = "true",
            ["ShouldCast:Procedures"] = "false",
            ["ShouldCast:Functions"] = "true",
            ["ShouldCast:UserDefinedTypes"] = "false",
            ["ShouldCast:XmlSchemaCollections"] = "false",
            ["ShouldCast:FullTextCatalogs"] = "false",
            ["ShouldCast:FullTextStopLists"] = "false",
        };
        // Both halves need them: extraction reads Source:*, the redeploy reads Target:*, and a missing
        // TrustServerCertificate surfaces only as "Error validating configured servers".
        foreach (var kv in ConnectionString.ReadProperties(root, "SqlServer:ConnectionProperties"))
        {
            values[$"Source:ConnectionProperties:{kv.Key}"] = kv.Value;
            values[$"Target:ConnectionProperties:{kv.Key}"] = kv.Value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }
}
