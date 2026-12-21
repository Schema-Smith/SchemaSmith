// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace Schema.IntegrationTests.GenuineOldBinary;

// The check before a column change, on the oldest servers the procedure is given to: stored rows a changed key would
// refuse, and a foreign key whose sides the change would part, stop the deploy before anything is dropped, with the key
// and the column as they were. [Explicit]: run once per old instance:
//   SmithySettings_SqlServer__Server=127.0.0.1 SmithySettings_SqlServer__Port=14330 //   SmithySettings_SqlServer__User=sa SmithySettings_SqlServer__Password='SchemaSmith!Old2026' //   dotnet test Schema/Schema.IntegrationTests --filter FullyQualifiedName~OldBinaryKeyPreCheckTests
[Explicit("Requires a genuine old SQL Server instance; run manually via the SmithySettings_SqlServer__* env vars.")]
[TestFixture]
public class OldBinaryKeyPreCheckTests
{
    private const string ProductName = "OldBinKeyCheck";
    private const string CaseSensitive = "Latin1_General_CS_AS", CaseInsensitive = "Latin1_General_CI_AS";

    private string _masterConnectionString = "";
    private string _server = "", _user = "", _password = "", _port = "";
    private Dictionary<string, string> _connProps = new();
    private int _serverMajor;
    private readonly List<string> _createdDbs = [];

    [OneTimeSetUp]
    public void OneTimeSetup()
    {
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        _server = config["SqlServer:Server"] ?? "127.0.0.1";
        _user = config["SqlServer:User"];
        _password = config["SqlServer:Password"];
        _port = config["SqlServer:Port"];
        _connProps = ConnectionString.ReadProperties(config, "SqlServer:ConnectionProperties");
        _masterConnectionString = ConnectionString.Build(Platform.SqlServer, _server, "master", _user, _password, _port, _connProps);

        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_masterConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        _serverMajor = TargetVersionDetector.Detect(cmd, Platform.SqlServer).ServerComparable;
    }

    [OneTimeTearDown]
    public void DropDatabases()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_masterConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        foreach (var db in _createdDbs)
        {
            cmd.CommandText = $"IF DB_ID(N'{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END";
            cmd.ExecuteNonQuery();
        }
    }

    private static string Tables(string codeCollation, string parentNType) => ModelXmlSerializer.ToIngestXml($$"""
        [{
            "Schema": "[dbo]", "Name": "[okc_p]",
            "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false },
                         { "Name": "[code]", "DataType": "VARCHAR(10)", "Collation": "{{codeCollation}}", "Nullable": true },
                         { "Name": "[n]", "DataType": "{{parentNType}}", "Nullable": true } ],
            "Indexes": [ { "Name": "[pk_okc_p]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" },
                         { "Name": "[ux_okc_p_code]", "Unique": true, "IndexColumns": "[code]" },
                         { "Name": "[ux_okc_p_n]", "Unique": true, "IndexColumns": "[n]" } ]
        },
        {
            "Schema": "[dbo]", "Name": "[okc_c]",
            "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[r]", "DataType": "INT", "Nullable": true } ],
            "Indexes": [ { "Name": "[pk_okc_c]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ],
            "ForeignKeys": [ { "Name": "[fk_okc_c_r]", "Columns": "[r]", "RelatedTableSchema": "[dbo]", "RelatedTable": "[okc_p]", "RelatedColumns": "[n]" } ]
        }]
        """, "Tables", "Table");

    [Test]
    public void ACollationChangeThatMakesStoredValuesRepeat_IsRefused_BeforeAnythingChanges()
    {
        WithKindledDatabase(cmd =>
        {
            Run(cmd, Tables(CaseSensitive, "INT"));
            Exec(cmd, "INSERT INTO dbo.okc_p (id, code, n) VALUES (1, 'a', 1), (2, 'A', 2)");

            var ex = Assert.Catch(() => Run(cmd, Tables(CaseInsensitive, "INT")));

            Assert.Multiple(() =>
            {
                Assert.That(ex?.Message, Does.Contain("[ux_okc_p_code] as declared").And.Contain("nothing was changed"), "refused, naming the index");
                Assert.That(Text(cmd, "SELECT collation_name FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.okc_p') AND [name] = 'code'"), Is.EqualTo(CaseSensitive), "the column as it was");
                Assert.That(Scalar(cmd, "SELECT COUNT(*) FROM sys.indexes WHERE [object_id] = OBJECT_ID('dbo.okc_p') AND [name] = 'ux_okc_p_code'"), Is.EqualTo(1), "and its index");
            });
        });
    }

    [Test]
    public void AReferencedColumnThatChangesTypeWithoutItsForeignKeyColumn_IsRefused_BeforeAnythingChanges()
    {
        WithKindledDatabase(cmd =>
        {
            Run(cmd, Tables(CaseSensitive, "INT"));
            Exec(cmd, "INSERT INTO dbo.okc_p (id, code, n) VALUES (1, 'a', 1); INSERT INTO dbo.okc_c (id, r) VALUES (1, 1)");

            var ex = Assert.Catch(() => Run(cmd, Tables(CaseSensitive, "BIGINT")));

            Assert.Multiple(() =>
            {
                Assert.That(ex?.Message, Does.Contain("[fk_okc_c_r] as declared").And.Contain("which SQL Server refuses"), "an INT key cannot reference a BIGINT column");
                Assert.That(Text(cmd, "SELECT TYPE_NAME(system_type_id) FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.okc_p') AND [name] = 'n'"), Is.EqualTo("int"), "the column as it was");
                Assert.That(Scalar(cmd, "SELECT COUNT(*) FROM sys.foreign_keys WHERE [name] = 'fk_okc_c_r'"), Is.EqualTo(1), "and the key");
            });
        });
    }

    [Test]
    public void TheRowsFit_TheChangeIsMade()
    {
        WithKindledDatabase(cmd =>
        {
            Run(cmd, Tables(CaseSensitive, "INT"));
            Exec(cmd, "INSERT INTO dbo.okc_p (id, code, n) VALUES (1, 'a', 1), (2, 'b', 2)");

            Run(cmd, Tables(CaseInsensitive, "INT"));

            Assert.Multiple(() =>
            {
                Assert.That(Text(cmd, "SELECT collation_name FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.okc_p') AND [name] = 'code'"), Is.EqualTo(CaseInsensitive));
                Assert.That(Scalar(cmd, "SELECT COUNT(*) FROM sys.indexes WHERE [object_id] = OBJECT_ID('dbo.okc_p') AND [name] = 'ux_okc_p_code'"), Is.EqualTo(1));
                Assert.That(Scalar(cmd, "SELECT COUNT(*) FROM sys.foreign_keys WHERE [name] = 'fk_okc_c_r'"), Is.EqualTo(1));
            });
        });
    }

    private void WithKindledDatabase(Action<IDbCommand> body)
    {
        var db = $"OldBinKeyCheck_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString()[..8]}";
        using (var master = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_masterConnectionString))
        {
            master.Open();
            using var create = master.CreateCommand();
            create.CommandText = $"CREATE DATABASE [{db}]; ALTER DATABASE [{db}] SET COMPATIBILITY_LEVEL = 100;";
            create.ExecuteNonQuery();
        }
        _createdDbs.Add(db);
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(
            ConnectionString.Build(Platform.SqlServer, _server, db, _user, _password, _port, _connProps));
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 0;
        ForgeKindler.KindleTheForge(cmd, Platform.SqlServer, forceReKindle: true, IngestEncoding.Xml, _serverMajor, "warn");
        body(cmd);
    }

    private static void Run(IDbCommand cmd, string tableXml)
    {
        cmd.CommandText = "SchemaSmith.TableQuench";
        cmd.CommandType = CommandType.StoredProcedure;
        cmd.Parameters.Clear();
        foreach (var (name, value) in new[] { ("@ProductName", ProductName), ("@TableDefinitions", tableXml) })
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value;
            cmd.Parameters.Add(p);
        }
        try { cmd.ExecuteNonQuery(); }
        finally
        {
            cmd.Parameters.Clear();
            cmd.CommandType = CommandType.Text;
        }
    }

    private static void Exec(IDbCommand cmd, string sql)
    {
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static int Scalar(IDbCommand cmd, string sql)
    {
        cmd.CommandText = sql;
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static string Text(IDbCommand cmd, string sql)
    {
        cmd.CommandText = sql;
        return cmd.ExecuteScalar()?.ToString();
    }
}
