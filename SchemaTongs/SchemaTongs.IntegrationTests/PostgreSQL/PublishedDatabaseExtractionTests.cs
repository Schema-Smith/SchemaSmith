// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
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
/// A source with a FOR ALL TABLES publication. An extraction installs SchemaSmith's helpers first, and PostgreSQL refused
/// its deletes from the published tables among them that had no replica identity, so nothing was extracted.
/// </summary>
[Category("PostgreSQL")]
[Category("Integration")]
[TestFixture]
[NonParallelizable]
public class PublishedDatabaseExtractionTests
{
    private string _db = "", _productPath = "";
    // Read once, before the extraction registers its own settings in the factory the helper reads.
    private IConfigurationRoot _config = null!;

    private void Run(string database, string sql)
    {
        var connectionString = ConnectionString.Build(Platform.PostgreSQL, _config["PostgreSQL:Server"], database, _config["PostgreSQL:User"],
            _config["PostgreSQL:Password"], _config["PostgreSQL:Port"], ConnectionString.ReadProperties(_config, "PostgreSQL:ConnectionProperties"));
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [SetUp]
    public void CreateTheDatabase()
    {
        FactoryContainer.Clear();
        _config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        _db = $"probe_pub_{Guid.NewGuid():N}"[..22];
        _productPath = Path.Join(Path.GetTempPath(), $"TongsPublished_{Guid.NewGuid():N}");
        Run("postgres", $"CREATE DATABASE \"{_db}\"");
        Run(_db, "CREATE TABLE public.item (id INT PRIMARY KEY, note VARCHAR(20)); CREATE PUBLICATION everything FOR ALL TABLES;");
    }

    [TearDown]
    public void DropTheDatabase()
    {
        Npgsql.NpgsqlConnection.ClearAllPools();
        // WITH (FORCE) arrived in PostgreSQL 13; ending the sessions first works on 12, the floor, too.
        Run("postgres", $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{_db}' AND pid <> pg_backend_pid()");
        Run("postgres", $"DROP DATABASE IF EXISTS \"{_db}\"");
        if (Directory.Exists(_productPath)) Directory.Delete(_productPath, true);
        FactoryContainer.Clear();
        LogFactory.Clear();
    }

    [Test]
    public void ADatabaseWithAPublicationForAllTables_Extracts()
    {
        var errors = new List<string>();
        var progress = Substitute.For<ILog>();
        progress.When(l => l.Error(Arg.Any<object>())).Do(ci => errors.Add(ci.ArgAt<object>(0)?.ToString() ?? ""));
        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Clear();
            LogFactory.Clear();
            var values = new Dictionary<string, string>
            {
                ["Source:Server"] = _config["PostgreSQL:Server"] ?? "127.0.0.1",
                ["Source:Port"] = _config["PostgreSQL:Port"],
                ["Source:User"] = _config["PostgreSQL:User"],
                ["Source:Password"] = _config["PostgreSQL:Password"],
                ["Source:Database"] = _db,
                ["Product:Path"] = _productPath,
                ["Product:Name"] = "PublishedProduct",
                ["Template:Name"] = "Main",
            };
            foreach (var kv in ConnectionString.ReadProperties(_config, "PostgreSQL:ConnectionProperties"))
                values[$"Source:ConnectionProperties:{kv.Key}"] = kv.Value;
            FactoryContainer.Register<IConfigurationRoot>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
            FactoryContainer.Register(Substitute.For<IEnvironment>());
            LogFactory.Register("ErrorLog", Substitute.For<ILog>());
            LogFactory.Register("ProgressLog", progress);
            var tongs = new global::SchemaTongs.SchemaTongs(Platform.PostgreSQL);

            tongs.CastTemplate();

            var template = Path.Join(_productPath, "Templates", "Main");
            Assert.Multiple(() =>
            {
                Assert.That(errors, Is.Empty);
                Assert.That(tongs.ExitCode, Is.Zero);
                Assert.That(Directory.GetFiles(Path.Join(template, "Tables"), "*item.json"), Has.Length.EqualTo(1), "the table was extracted");
                Assert.That(Directory.GetFiles(Path.Join(template, "Publications")), Has.Length.EqualTo(1), "and the publication");
            });
        }
    }
}
