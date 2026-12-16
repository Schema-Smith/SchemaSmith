// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

// In this folder, not beside its siblings in GenuineOldBinary/, because it tests SQL Server only and that folder counts as shared
// by every engine's gates; the namespace is what scripts/run-genuine-sweep.sh selects it by.
namespace Schema.IntegrationTests.GenuineOldBinary;

// Two templates' indexed views in one database, on a genuine pre-2016 binary: each deploy keeps the other template's view,
// takes over one no template is recorded for, and drops only its own. The XML IndexedViewQuench is the one these run.
[Explicit("Requires a genuine pre-2016 SQL Server instance; run manually via the SmithySettings_SqlServer__* env vars.")]
[TestFixture]
public class OldBinaryIndexedViewScopeTests
{
    private string _server = "", _user = "", _password = "", _port = "";
    private Dictionary<string, string> _connProps = new();
    private int _serverMajor;
    private readonly List<string> _createdDbs = [];

    [OneTimeSetUp]
    public void ReadTarget()
    {
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        _server = config["SqlServer:Server"] ?? "127.0.0.1";
        _user = config["SqlServer:User"];
        _password = config["SqlServer:Password"];
        _port = config["SqlServer:Port"];
        _connProps = ConnectionString.ReadProperties(config, "SqlServer:ConnectionProperties");
        using var conn = Open("master");
        using var cmd = conn.CreateCommand();
        _serverMajor = TargetVersionDetector.Detect(cmd, Platform.SqlServer).ServerComparable;
    }

    [TestCase(false)]
    [TestCase(true)]
    public void EachTemplateKeepsTheOthersView_AndDropsOnlyItsOwn(bool compat100)
    {
        if (_serverMajor >= 13)
            Assert.Ignore($"Detected SQL Server major {_serverMajor} (2016+); this old-binary runtime path only matters below 2016.");

        var db = $"OldBinIvScope_{Guid.NewGuid():N}"[..28];
        using (var master = Open("master"))
        {
            Exec(master, $"CREATE DATABASE [{db}];" + (compat100 ? $" ALTER DATABASE [{db}] SET COMPATIBILITY_LEVEL = 100;" : ""));
            _createdDbs.Add(db);
        }
        using var conn = Open(db);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandTimeout = 0;
            ForgeKindler.KindleTheForge(cmd, Platform.SqlServer, forceReKindle: true, IngestEncoding.Xml, _serverMajor, "warn");
        }
        Exec(conn, "CREATE TABLE dbo.Src (Id INT NOT NULL PRIMARY KEY, Code NVARCHAR(50) NOT NULL)");

        Quench(conn, "Main", "v_a", "v_a2");
        Quench(conn, "Report", "v_b");
        var (a, b) = (IdOf(conn, "v_a"), IdOf(conn, "v_b"));
        Assert.That(new[] { a, b }, Has.None.Zero, "both templates' views exist after one deploy");

        // As a release that recorded no template left it.
        Exec(conn, "EXEC sp_dropextendedproperty 'SchemaSmith_Template', 'SCHEMA', 'dbo', 'VIEW', 'v_b'");
        Quench(conn, "Main", "v_a");
        Assert.Multiple(() =>
        {
            Assert.That(IdOf(conn, "v_a"), Is.EqualTo(a), "unchanged, so not rebuilt");
            Assert.That(IdOf(conn, "v_b"), Is.EqualTo(b), "another template's view is kept");
            Assert.That(IdOf(conn, "v_a2"), Is.Zero, "Main no longer declares this one");
        });

        Quench(conn, "Report", "v_b");
        Assert.Multiple(() =>
        {
            Assert.That(IdOf(conn, "v_b"), Is.EqualTo(b), "taken over without a rebuild");
            Assert.That(Scalar(conn, "SELECT CAST(value AS NVARCHAR(256)) FROM sys.extended_properties WHERE major_id = OBJECT_ID('dbo.v_b') AND name = 'SchemaSmith_Template'"),
                Is.EqualTo("Report"));
        });
    }

    private static void Quench(IDbConnection conn, string template, params string[] views)
    {
        var json = "[" + string.Join(",", Array.ConvertAll(views, v => $$"""
            { "Schema": "[dbo]", "Name": "[{{v}}]", "Definition": "SELECT [Code], COUNT_BIG(*) AS [N] FROM [dbo].[Src] GROUP BY [Code]",
              "Indexes": [ { "Name": "[CIX_{{v}}]", "Unique": true, "Clustered": true, "IndexColumns": "[Code]" } ] }
            """)) + "]";
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 0;
        cmd.CommandText = "EXEC SchemaSmith.IndexedViewQuench @ProductName = 'OldBinIvScope', @IndexedViewSchema = @v, @WhatIf = 0, @UpdateFillFactor = 0, @TemplateName = @t, @SchemaName = N''";
        AddParam(cmd, "@v", ModelXmlSerializer.ToIngestXml(json, "IndexedViews", "IndexedView"));
        AddParam(cmd, "@t", template);
        cmd.ExecuteNonQuery();
    }

    private static void AddParam(IDbCommand cmd, string name, string value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }

    private static int IdOf(IDbConnection conn, string view) => Convert.ToInt32(Scalar(conn, $"SELECT ISNULL(OBJECT_ID('dbo.{view}', 'V'), 0)"));

    private static object Scalar(IDbConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static void Exec(IDbConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private IDbConnection Open(string db)
    {
        var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(ConnectionString.Build(Platform.SqlServer, _server, db, _user, _password, _port, _connProps));
        conn.Open();
        return conn;
    }

    [OneTimeTearDown]
    public void DropDatabases()
    {
        using var conn = Open("master");
        using var cmd = conn.CreateCommand();
        foreach (var db in _createdDbs) Schema.IntegrationTests.SqlServer.TestDatabaseDrop.Drop(cmd, db);
    }
}
