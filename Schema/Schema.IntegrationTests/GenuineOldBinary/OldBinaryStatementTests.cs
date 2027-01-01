// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using Microsoft.Data.SqlClient;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace Schema.IntegrationTests.GenuineOldBinary;

// Statements a deploy runs outside the create path the sibling fixtures cover, each of which once used syntax or a
// function a supported old server does not have: the deploy's work lock and the kindle lock's holder, read from C#; the
// destructive-change gate's type change; the index-only ingest; the restore of a foreign key a rebuild set
// aside; and a rebuild, which gives the new table the keys and checks of the old one.
// Runs on every instance of the sweep. [Explicit]: run once per old instance:
//   SmithySettings_SqlServer__Server=127.0.0.1 SmithySettings_SqlServer__Port=14330 \
//   SmithySettings_SqlServer__User=sa SmithySettings_SqlServer__Password='SchemaSmith!Old2026' \
//   dotnet test Schema/Schema.IntegrationTests --filter FullyQualifiedName~OldBinaryStatementTests
[Explicit("Requires a genuine old SQL Server instance; run manually via the SmithySettings_SqlServer__* env vars.")]
[TestFixture]
public class OldBinaryStatementTests
{
    private const string ProductName = "OldBinStatements";

    // Where a value declared in another case than the catalog's is a change unless the deploy upper-cased it.
    private const string CaseSensitive = "Latin1_General_CS_AS";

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

        using var conn = Open(_masterConnectionString);
        using var cmd = conn.CreateCommand();
        _serverMajor = TargetVersionDetector.Detect(cmd, Platform.SqlServer).ServerComparable;
    }

    [Test]
    public void TheWorkLock_IsJoined_AndRefusedWhileAnotherSessionHoldsItAlone()
    {
        const string key = "OldBinStatements|Main|";
        using var conn = Open(_masterConnectionString);
        using var cmd = conn.CreateCommand();
        using var other = Open(_masterConnectionString);
        using var holder = other.CreateCommand();

        DeployLock.JoinWork(cmd, Platform.SqlServer, key);
        Assert.That(Text(cmd, $"SELECT APPLOCK_MODE('public', N'{DeployLock.LockName(key)}:work', 'Session')"), Is.EqualTo("Shared"));
        DeployLock.LeaveWork(cmd, Platform.SqlServer, key);

        holder.CommandText = $"EXEC sp_getapplock @Resource = N'{DeployLock.LockName(key)}:work', @LockMode = 'Exclusive', @LockOwner = 'Session'";
        holder.ExecuteNonQuery();
        var refused = Assert.Throws<SqlException>(() => DeployLock.JoinWork(cmd, Platform.SqlServer, key));
        Assert.That(refused!.Message, Is.EqualTo("The deploy's work lock could not be joined"));
    }

    [Test]
    public void ARunWaitingForAnotherRunsKindle_IsToldWhichSessionHoldsIt()
    {
        using var conn = Open(_masterConnectionString);
        using var cmd = conn.CreateCommand();
        using var other = Open(_masterConnectionString);
        using var holder = other.CreateCommand();
        var session = Text(holder, "SELECT CAST(@@SPID AS VARCHAR(10))");

        ForgeKindler.AcquireKindleLock(holder, Platform.SqlServer);
        try
        {
            Assert.That(ForgeKindler.KindleLockHolder(cmd, Platform.SqlServer),
                Does.Contain($"session {session}, login {_user}, host ").And.Match(@", program .*, connected \d+ s"));
        }
        finally
        {
            ForgeKindler.ReleaseKindleLock(holder, Platform.SqlServer);
        }
    }

    // An existing table quenched again with changes: a column added, one dropped, one narrowed and a default changed.
    [Test]
    public void AnExistingTableIsChanged_AndTheDestructiveChangeGateNamesWhatItLoses()
    {
        WithKindledDatabase(cmd =>
        {
            Run(cmd, "SchemaSmith.TableQuench", Table("""
                { "Name": "[V]", "DataType": "DECIMAL(10,4)", "Nullable": true }, { "Name": "[Gone]", "DataType": "INT", "Nullable": true },
                { "Name": "[D]", "DataType": "INT", "Nullable": false, "Default": "1" }
                """));
            Execute(cmd, "INSERT INTO dbo.OldBinStatements (Id, V) VALUES (1, 1.2345)");
            Execute(cmd, "CREATE INDEX ix_gone ON dbo.OldBinStatements (D) WHERE Gone IS NOT NULL");
            Execute(cmd, "ALTER TABLE dbo.OldBinStatements ADD CONSTRAINT ck_gone CHECK (Gone > 0)");
            Execute(cmd, "CREATE STATISTICS st_gone ON dbo.OldBinStatements (Gone)");

            var change = Table("""
                { "Name": "[V]", "DataType": "decimal(10,2)", "Nullable": true }, { "Name": "[D]", "DataType": "INT", "Nullable": false, "Default": "2" },
                { "Name": "[Added]", "DataType": "datetime2", "Nullable": true }
                """);
            var refused = Assert.Throws<SqlException>(() => Run(cmd, "SchemaSmith.TableQuench", change, ("@DestructiveChangePolicy", "fail")));
            Assert.That(refused!.Message, Does.Contain("OldBinStatements.V").And.Contain("column dbo.OldBinStatements.Gone dropped together with check constraint dbo.OldBinStatements.ck_gone, "
                + "index dbo.OldBinStatements.ix_gone, statistics dbo.OldBinStatements.st_gone"));

            Execute(cmd, "DELETE FROM SchemaSmith.ChangeAudit WHERE SessionId = @@SPID");
            Run(cmd, "SchemaSmith.TableQuench", change);
            Assert.Multiple(() =>
            {
                Assert.That(Text(cmd, "SELECT TOP 1 Detail FROM SchemaSmith.ChangeAudit WHERE SessionId = @@SPID AND ActionType = 'destructive' AND ObjectName LIKE '%.V'"),
                    Is.EqualTo("DECIMAL(10,4) -> DECIMAL(10,2)").IgnoreCase);
                Assert.That(Text(cmd, "SELECT STUFF((SELECT ',' + [name] FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.OldBinStatements') ORDER BY [name] FOR XML PATH('')), 1, 1, '')"),
                    Is.EqualTo("Added,D,Id,V"));
                Assert.That(Text(cmd, "SELECT [definition] FROM sys.default_constraints WHERE parent_object_id = OBJECT_ID('dbo.OldBinStatements')"), Is.EqualTo("((2))"));
                Assert.That(Text(cmd, "SELECT CAST(V AS VARCHAR(10)) FROM dbo.OldBinStatements"), Is.EqualTo("1.23"));
            });

            Execute(cmd, "DELETE FROM SchemaSmith.ChangeAudit WHERE SessionId = @@SPID");
            Run(cmd, "SchemaSmith.TableQuench", change);
            Assert.That(Text(cmd, "SELECT CAST(COUNT(*) AS VARCHAR(10)) FROM SchemaSmith.ChangeAudit WHERE SessionId = @@SPID AND ActionType IN ('created', 'dropped', 'modified', 'destructive')"),
                Is.EqualTo("0"), "a redeploy leaves the table alone");
        }, CaseSensitive);
    }

    [Test]
    public void AComputedColumnMadeOrdinary_IsReplaced_AndNamedAsDestructive()
    {
        WithKindledDatabase(cmd =>
        {
            Run(cmd, "SchemaSmith.TableQuench", Table("""{ "Name": "[V]", "DataType": "INT", "Nullable": true, "ComputedExpression": "[Id]*(2)" }"""));
            Execute(cmd, "INSERT INTO dbo.OldBinStatements (Id) VALUES (1)");
            Execute(cmd, "DELETE FROM SchemaSmith.ChangeAudit WHERE SessionId = @@SPID");

            Run(cmd, "SchemaSmith.TableQuench", Table("""{ "Name": "[V]", "DataType": "INT", "Nullable": true }"""));

            Assert.Multiple(() =>
            {
                Assert.That(Text(cmd, "SELECT CAST(is_computed AS VARCHAR(1)) FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.OldBinStatements') AND [name] = 'V'"), Is.EqualTo("0"));
                Assert.That(Text(cmd, "SELECT TOP 1 Detail FROM SchemaSmith.ChangeAudit WHERE SessionId = @@SPID AND ActionType = 'destructive'"), Is.EqualTo("computed -> INT"));
            });
        }, CaseSensitive);
    }

    [Test]
    public void AnIndexOnlyQuench_ReadsItsFoldedValuesInAnyCase()
    {
        WithKindledDatabase(cmd =>
        {
            Execute(cmd, "CREATE TABLE dbo.OldBinStatements (Id INT NOT NULL CONSTRAINT PK_OldBinStatements PRIMARY KEY CLUSTERED, V INT NULL, Doc XML NULL)");
            var xml = ModelXmlSerializer.ToIngestXml("""
                [{ "Schema": "[dbo]", "Name": "[OldBinStatements]", "OnlineApply": "off",
                   "Indexes": [{ "Name": "[IX_OldBinStatements]", "IndexColumns": "[V]" }],
                   "XmlIndexes": [
                     { "Name": "[PXML_OldBinStatements]", "IsPrimary": true, "Column": "[Doc]" },
                     { "Name": "[SXML_OldBinStatements]", "IsPrimary": false, "Column": "[Doc]", "PrimaryIndex": "[PXML_OldBinStatements]", "SecondaryIndexType": "value" }] }]
                """, "Tables", "Table");

            Run(cmd, "SchemaSmith.IndexOnlyQuench", xml);
            Assert.That(Text(cmd, "SELECT secondary_type_desc FROM sys.xml_indexes WHERE [name] = 'SXML_OldBinStatements'"), Is.EqualTo("VALUE"));

            Execute(cmd, "DELETE FROM SchemaSmith.ChangeAudit WHERE SessionId = @@SPID");
            Run(cmd, "SchemaSmith.IndexOnlyQuench", xml);
            Assert.That(Text(cmd, "SELECT CAST(COUNT(*) AS VARCHAR(10)) FROM SchemaSmith.ChangeAudit WHERE SessionId = @@SPID AND ActionType IN ('created', 'dropped', 'modified')"),
                Is.EqualTo("0"), "a redeploy leaves the indexes alone");
        }, CaseSensitive);
    }

    // A key recorded as not trusted by a run that stopped, over rows that break it: the deploy says what to do about it.
    [Test]
    public void ASetAsideForeignKeyThatRowsBreak_IsReportedWithItsRemedy()
    {
        WithKindledDatabase(cmd =>
        {
            const string column = """{ "Name": "[V]", "DataType": "INT", "Nullable": true }""";
            Run(cmd, "SchemaSmith.TableQuench", Table(column));
            Execute(cmd, "INSERT INTO dbo.OldBinStatements (Id, V) VALUES (1, 99)");
            Execute(cmd, "INSERT INTO SchemaSmith.RebuildSetAsideForeignKeys (ChildSchema, ChildTable, KeyName, ParentSchema, ParentTable, ChildColumnNames, ReferencedColumnNames, "
                         + "DeleteAction, UpdateAction, NotForReplication, WasTrusted, WasEnabled, Declared) "
                         + "VALUES (N'dbo', N'OldBinStatements', N'FK_OldBinStatements', N'dbo', N'OldBinStatements', N'[V]', N'[Id]', N'NO ACTION', N'NO ACTION', 0, 0, 1, 1)");

            var refused = Assert.Throws<SqlException>(() => Run(cmd, "SchemaSmith.TableQuench", Table(column, """
                , "ForeignKeys": [{ "Name": "[FK_OldBinStatements]", "Columns": "[V]", "RelatedTableSchema": "[dbo]", "RelatedTable": "[OldBinStatements]", "RelatedColumns": "[Id]", "DeleteAction": "no action" }]
                """)));
            Assert.That(refused!.Message, Does.Contain("was not trusted when a run that stopped").And.Contain("WITH NOCHECK ADD CONSTRAINT")
                .And.Contain("The engine said: ").And.Contain("FK_OldBinStatements"));
        });
    }

    [Test]
    public void ARebuiltTable_HasItsKeysAndChecks_WithoutALaterStepMakingThem()
    {
        WithKindledDatabase(cmd =>
        {
            const string rules = """
                , "CheckConstraints": [{ "Name": "[CK_OldBinStatements]", "Expression": "[V] > 0" }],
                  "ForeignKeys": [{ "Name": "[FK_OldBinStatements]", "Columns": "[P]", "RelatedTableSchema": "[dbo]", "RelatedTable": "[OldBinStatements]", "RelatedColumns": "[Id]" }]
                """;
            static string Columns(string type) => $$"""{ "Name": "[V]", "DataType": "INT", "Nullable": true }, { "Name": "[P]", "DataType": "INT", "Nullable": true }, { "Name": "[N]", "DataType": "{{type}}", "Nullable": true }""";
            const string live = "SELECT STUFF((SELECT ',' + [name] FROM (SELECT [name] FROM sys.indexes WHERE [object_id] = OBJECT_ID('dbo.OldBinStatements') AND index_id > 0 "
                                + "UNION ALL SELECT [name] FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID('dbo.OldBinStatements') AND is_not_trusted = 0 "
                                + "UNION ALL SELECT [name] FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID('dbo.OldBinStatements') AND is_not_trusted = 0) x ORDER BY [name] FOR XML PATH('')), 1, 1, '')";
            Run(cmd, "SchemaSmith.TableQuench", Table(Columns("INT"), rules));
            Execute(cmd, "INSERT INTO dbo.OldBinStatements (Id, V, P) VALUES (1, 1, 1)");
            var before = Text(cmd, live);

            Execute(cmd, "DELETE FROM SchemaSmith.ChangeAudit WHERE SessionId = @@SPID");
            Run(cmd, "SchemaSmith.TableQuench", Table(Columns("BIGINT"), rules), ("@RebuildPolicyMode", "ALWAYS"));

            Assert.Multiple(() =>
            {
                Assert.That(before, Is.EqualTo("CK_OldBinStatements,FK_OldBinStatements,PK_OldBinStatements"));
                Assert.That(Text(cmd, live), Is.EqualTo(before));
                Assert.That(Text(cmd, "SELECT COUNT(*) FROM SchemaSmith.ChangeAudit WHERE SessionId = @@SPID AND ActionType = 'rebuilt'"), Is.EqualTo("1"), "the table was rebuilt");
                Assert.That(Text(cmd, "SELECT ISNULL(STUFF((SELECT ',' + ObjectName FROM SchemaSmith.ChangeAudit WHERE SessionId = @@SPID AND ObjectType NOT IN ('table', 'column') FOR XML PATH('')), 1, 1, ''), '')"),
                    Is.Empty, "made by a later step");
            });
        });
    }

    private static string Table(string column, string more = "") => ModelXmlSerializer.ToIngestXml($$"""
        [{ "Schema": "[dbo]", "Name": "[OldBinStatements]",
           "Columns": [{ "Name": "[Id]", "DataType": "INT", "Nullable": false }, {{column}}],
           "Indexes": [{ "Name": "[PK_OldBinStatements]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[Id]" }]{{more}} }]
        """, "Tables", "Table");

    private void WithKindledDatabase(Action<IDbCommand> body, string collation = "SQL_Latin1_General_CP1_CI_AS")
    {
        var db = $"OldBinStatements_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString()[..8]}";
        using (var master = Open(_masterConnectionString))
        using (var create = master.CreateCommand())
            Execute(create, $"CREATE DATABASE [{db}] COLLATE {collation}; ALTER DATABASE [{db}] SET COMPATIBILITY_LEVEL = 100;");
        _createdDbs.Add(db);
        using var conn = Open(ConnectionString.Build(Platform.SqlServer, _server, db, _user, _password, _port, _connProps));
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 0;
        ForgeKindler.KindleTheForge(cmd, Platform.SqlServer, forceReKindle: true, IngestEncoding.Xml, _serverMajor, "warn");
        body(cmd);
    }

    private static IDbConnection Open(string connectionString)
    {
        var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(connectionString);
        conn.Open();
        return conn;
    }

    private static void Run(IDbCommand cmd, string proc, string tableXml, params (string Name, string Value)[] more)
    {
        cmd.CommandText = proc;
        cmd.CommandType = CommandType.StoredProcedure;
        cmd.Parameters.Clear();
        foreach (var (name, value) in (IEnumerable<(string, string)>)[("@ProductName", ProductName), ("@TableDefinitions", tableXml), .. more])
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

    private static void Execute(IDbCommand cmd, string sql)
    {
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static string Text(IDbCommand cmd, string sql)
    {
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar());
    }

    [OneTimeTearDown]
    public void TearDown()
    {
        using var conn = Open(_masterConnectionString);
        using var cmd = conn.CreateCommand();
        foreach (var db in _createdDbs)
            Schema.IntegrationTests.SqlServer.TestDatabaseDrop.Drop(cmd, db);
    }
}
