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
using Schema.IntegrationTests.Shared;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaTongs.IntegrationTests.PostgreSQL;

/// <summary>
/// A deploy reads the folders Template.json declares. PostgreSQL's scripts were written to the default folders whatever the
/// template declared, so a renamed one stayed empty, its objects were not deployed, and cleanup deleted the files moved into it.
/// </summary>
[Category("PostgreSQL")]
[NonParallelizable]
public class FolderMappingExtractionTests
{
    private string _connectionString = "", _db = "", _package = "";

    private static readonly Dictionary<string, string> Kinds = new()
    {
        ["Schemas"] = "app.sql", ["DomainTypes"] = "public.d.json", ["EnumTypes"] = "public.e.json", ["CompositeTypes"] = "public.ct.sql", ["Collations"] = "public.c.sql",
        ["Functions"] = "public.f.sql", ["TriggerFunctions"] = "public.tf.sql", ["WindowFunctions"] = "public.w.sql", ["Aggregates"] = "public.agg.sql", ["Procedures"] = "public.p.sql",
        ["Sequences"] = "public.s.json", ["Publications"] = "pub.sql", ["Rules"] = "public.t.r.sql", ["Triggers"] = "public.t.tr.sql", ["Views"] = "public.v.sql",
        ["RangeTypes"] = "public.rt.sql", ["Casts"] = "", ["Operators"] = "", ["TextSearchConfigurations"] = "", ["EventTriggers"] = "",
    };

    [OneTimeSetUp]
    public void ADatabaseWithOneObjectOfEachKind()
    {
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        _connectionString = ConnectionString.Build(Platform.PostgreSQL, config["PostgreSQL:Server"], "postgres", config["PostgreSQL:User"], config["PostgreSQL:Password"], config["PostgreSQL:Port"],
            ConnectionString.ReadProperties(config, "PostgreSQL:ConnectionProperties"));
        _db = $"TongsFolders_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..8]}";
        _package = Path.Join(Path.GetTempPath(), _db);
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = DatabaseDdlTimeout.Seconds;
        cmd.CommandText = $"CREATE DATABASE \"{_db}\"";
        cmd.ExecuteNonQuery();
        conn.ChangeDatabase(_db);
        cmd.CommandText = """
            CREATE SCHEMA app;
            CREATE TABLE t (id INT);
            CREATE DOMAIN d AS INT;
            CREATE TYPE e AS ENUM ('x');
            CREATE TYPE ct AS (n INT);
            CREATE COLLATION c FROM "C";
            CREATE FUNCTION f() RETURNS INT LANGUAGE sql AS 'SELECT 1';
            CREATE FUNCTION tf() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RETURN NEW; END';
            CREATE FUNCTION as_t(ct) RETURNS TEXT LANGUAGE sql AS 'SELECT ''ct''';
            CREATE FUNCTION same(ct, ct) RETURNS BOOLEAN LANGUAGE sql AS 'SELECT TRUE';
            CREATE FUNCTION ev() RETURNS event_trigger LANGUAGE plpgsql AS 'BEGIN END';
            CREATE FUNCTION w() RETURNS BIGINT LANGUAGE internal WINDOW AS 'window_row_number';
            CREATE AGGREGATE agg(INT) (SFUNC = int4pl, STYPE = INT);
            CREATE PROCEDURE p() LANGUAGE sql AS 'SELECT 1';
            CREATE SEQUENCE s;
            CREATE PUBLICATION pub FOR TABLE t;
            CREATE RULE r AS ON DELETE TO t DO INSTEAD NOTHING;
            CREATE TRIGGER tr BEFORE INSERT ON t FOR EACH ROW EXECUTE FUNCTION tf();
            CREATE VIEW v AS SELECT id FROM t;
            CREATE TYPE rt AS RANGE (SUBTYPE = INT);
            CREATE CAST (ct AS TEXT) WITH FUNCTION as_t(ct);
            CREATE OPERATOR === (LEFTARG = ct, RIGHTARG = ct, FUNCTION = same);
            CREATE TEXT SEARCH CONFIGURATION tsc (COPY = simple);
            CREATE EVENT TRIGGER et ON ddl_command_end EXECUTE FUNCTION ev();
            """;
        cmd.ExecuteNonQuery();
    }

    [OneTimeTearDown]
    public void DropIt()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = DatabaseDdlTimeout.Seconds;
        cmd.CommandText = $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{_db}' AND pid <> pg_backend_pid()";
        cmd.ExecuteNonQuery();
        cmd.CommandText = $"DROP DATABASE IF EXISTS \"{_db}\"";
        cmd.ExecuteNonQuery();
        if (Directory.Exists(_package)) Directory.Delete(_package, true);
    }

    [Test]
    public void EveryKindIsWrittenWhereTheTemplateDeclaresIt_AndAnotherExtractionKeepsItThere()
    {
        Extract();
        var first = Written();
        var declared = JsonHelper.Load<Template>(Path.Join(_package, "Templates", "Main", "Template.json")).ScriptFolders;
        Extract();

        Assert.Multiple(() =>
        {
            foreach (var (kind, file) in Kinds)
            {
                Assert.That(declared.Where(f => f.ObjectType.ToString() == kind).Select(f => f.FolderPath), Is.EqualTo(new[] { "My" + kind }), $"the template declares the folder mapped for {kind}");
                Assert.That(first.Where(f => f.StartsWith($"My{kind}/", StringComparison.Ordinal)), file == "" ? Is.Not.Empty : Does.Contain($"My{kind}/{file}"), $"{kind} in: " + string.Join(", ", first));
            }
            Assert.That(first.Where(f => !f.StartsWith("My", StringComparison.Ordinal)), Is.EqualTo(new[] { "Tables/t.json" }), "nothing is written where no deploy reads it");
            Assert.That(Written(), Is.EqualTo(first), "cleanup takes no file whose object is there");
        });
    }

    // orders.json is public.orders: sales.orders in the database kept the file of the dropped table, which the next deploy then created again.
    [Test]
    public void TheFileOfADroppedPublicTable_GoesAlthoughAnotherSchemaHasATableOfThatName()
    {
        Exec("CREATE SCHEMA sales; CREATE TABLE sales.orders (id INT); CREATE TABLE public.orders (id INT)");
        Extract();
        Assert.That(Written(), Does.Contain("Tables/orders.json").And.Contain("Tables/sales.orders.json"), "setup");

        Exec("DROP TABLE public.orders");
        Extract();
        var left = Written().Where(f => f.Contains("orders")).ToList();
        Exec("DROP SCHEMA sales CASCADE");
        Extract();

        Assert.That(left, Is.EqualTo(new[] { "Tables/sales.orders.json" }));
    }

    private void Exec(string sql)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_db);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private List<string> Written()
    {
        var root = Path.Join(_package, "Templates", "Main");
        return Directory.GetFiles(root, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .Where(f => f.Contains('/') && !f.StartsWith("Logs/", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
    }

    private void Extract()
    {
        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Clear();
            LogFactory.Clear();
            var root = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
            var values = new Dictionary<string, string>
            {
                ["Source:Server"] = root["PostgreSQL:Server"], ["Source:Port"] = root["PostgreSQL:Port"], ["Source:User"] = root["PostgreSQL:User"], ["Source:Password"] = root["PostgreSQL:Password"],
                ["Source:Database"] = _db, ["Product:Path"] = _package, ["Product:Name"] = "FolderMappingProductPg", ["Template:Name"] = "Main",
                ["ShouldCast:ValidateScripts"] = "false", ["OrphanHandling:Mode"] = "DetectDeleteAndCleanup"
            };
            foreach (var kind in Kinds.Keys) values[$"FolderMapping:{kind}"] = "My" + kind;
            foreach (var kv in ConnectionString.ReadProperties(root, "PostgreSQL:ConnectionProperties")) values[$"Source:ConnectionProperties:{kv.Key}"] = kv.Value;
            FactoryContainer.Register<IConfigurationRoot>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
            FactoryContainer.Register(Substitute.For<IEnvironment>());
            LogFactory.Register("ErrorLog", Substitute.For<ILog>());
            LogFactory.Register("ProgressLog", Substitute.For<ILog>());
            try
            {
                new global::SchemaTongs.SchemaTongs(Platform.PostgreSQL).CastTemplate();
            }
            finally
            {
                FactoryContainer.Clear();
                LogFactory.Clear();
            }
        }
    }
}
