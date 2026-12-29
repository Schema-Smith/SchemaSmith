// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.ServerSettings;

/// <summary>
/// A deploy, not only kindling, on a server whose settings the temporary tables it works with do not suit by default. Where
/// innodb_default_row_format is COMPACT or REDUNDANT, several index a column wider than the 767 bytes those formats allow, or
/// hold more long columns than fit one row; where every table needs a primary key, one without it is refused. The tests change
/// server-wide settings, so they run only against a throwaway container (scripts/run-server-settings-legs.sh).
/// </summary>
[NonParallelizable]
public abstract class ServerDefaultsDeploySharedTests : ObjectScriptDeployFixture
{
    private readonly string _db = $"deploy_defaults_{Guid.NewGuid():N}"[..30];
    private string _savedFormat;

    protected abstract string RequirePrimaryKey { get; }

    protected override string MainDb => _db;
    protected override string MainConnectionString => TestConnection(_db);
    protected override string ProductName => "ServerDefaults";

    private object OnTheServer(string sql)
    {
        using var server = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(TestConnection(null));
        server.Open();
        using var cmd = server.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    protected override void BeforeConnecting()
    {
        if (Environment.GetEnvironmentVariable("SCHEMASMITH_DISPOSABLE_SERVER") != "1")
            Assert.Ignore("This changes a server-wide default: run it with scripts/run-server-settings-legs.sh, never against a shared server.");
        _savedFormat = OnTheServer("SELECT @@GLOBAL.innodb_default_row_format")?.ToString();
        OnTheServer($"CREATE DATABASE `{_db}`");
    }

    [TearDown]
    public void PutTheSettingsBack()
    {
        if (_savedFormat == null) return;
        OnTheServer($"SET GLOBAL innodb_default_row_format = '{_savedFormat}'");
        if (CanRequirePrimaryKeys()) OnTheServer($"SET GLOBAL {RequirePrimaryKey} = 0");
    }

    private bool CanRequirePrimaryKeys() => OnTheServer($"SHOW GLOBAL VARIABLES LIKE '{RequirePrimaryKey}'") != null;

    [OneTimeTearDown]
    public void DropTheDatabase()
    {
        if (_savedFormat != null) OnTheServer($"DROP DATABASE IF EXISTS `{_db}`");
    }

    // Automatic data delivery needs MySQL 8.0; below it the package carries no data.
    private bool HasDelivery() => Platform != Platform.MySQL || Scalar("SELECT VERSION()")?.ToString()?.StartsWith("5.", StringComparison.Ordinal) != true;

    private void WriteParent(bool changed)
    {
        var delivery = HasDelivery() ? """, "DataDelivery": { "ContentFile": "Data/parent.tabledata", "MergeType": "Insert/Update/Delete" }""" : "";
        var more = changed ? """, { "Name": "extra", "DataType": "INT", "Nullable": true }""" : "";
        var index = changed ? """, { "Name": "ix_name", "IndexColumns": "name" }""" : "";
        var check = changed ? """, "CheckConstraints": [ { "Name": "ck_name", "Expression": "`name` <> ''" } ]""" : "";
        WriteFile("Tables", "parent.json", $$"""
            { "Name": "parent",
              "Columns": [ { "Name": "code", "DataType": "VARCHAR(100)", "Nullable": false }, { "Name": "part", "DataType": "VARCHAR(100)", "Nullable": false },
                           { "Name": "name", "DataType": "VARCHAR({{(changed ? 80 : 50)}})", "Nullable": true }{{more}} ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "code,part" }{{index}} ]{{check}}{{delivery}} }
            """);
        WriteFile("Data", "parent.tabledata", changed
            ? """[ { "code": "a", "part": "1", "name": "one, changed" }, { "code": "c", "part": "1", "name": "three" } ]"""
            : """[ { "code": "a", "part": "1", "name": "one" }, { "code": "b", "part": "1", "name": "two" } ]""");
    }

    private string Rows() => Scalar("SELECT GROUP_CONCAT(CONCAT(code, '=', name) ORDER BY code SEPARATOR ', ') FROM parent")?.ToString();

    private string RowFormat(string table) =>
        Scalar($"SELECT UPPER(row_format) FROM information_schema.tables WHERE table_schema = '{_db}' AND table_name = '{table}'")?.ToString();

    [Test]
    public void ADeploy_CreatesChangesAndFillsTables_InEachRowFormat([Values("COMPACT", "REDUNDANT")] string format)
    {
        OnTheServer($"SET GLOBAL innodb_default_row_format = '{format}'");
        DeployChangeAndPreview();
        Assert.Multiple(() =>
        {
            Assert.That(RowFormat("parent"), Is.EqualTo(format), "a table that declares no RowFormat takes the server's default");
            Assert.That(RowFormat("wide"), Is.EqualTo("DYNAMIC"), "a declared RowFormat wins");
        });
    }

    [Test]
    public void ADeploy_CreatesChangesAndFillsTables_WhereEveryTableNeedsAPrimaryKey()
    {
        if (!CanRequirePrimaryKeys()) Assert.Ignore($"{RequirePrimaryKey} arrived in MySQL 8.0.13.");
        OnTheServer($"SET GLOBAL {RequirePrimaryKey} = 1");
        Assert.That(() => OnTheServer($"CREATE TABLE `{_db}`.no_key (a INT)"), Throws.Exception, "the server must refuse a table without a primary key, or this test proves nothing");
        DeployChangeAndPreview();
    }

    private void DeployChangeAndPreview()
    {
        Exec("DROP TABLE IF EXISTS child, wide, parent");
        WritePackage("", "Data");
        WriteParent(changed: false);
        Deploy(deliverData: true);
        if (HasDelivery()) Assert.That(Rows(), Is.EqualTo("a=one, b=two"));

        WriteParent(changed: true);
        WriteFile("Tables", "child.json", """
            { "Name": "child",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "code", "DataType": "VARCHAR(100)", "Nullable": true }, { "Name": "part", "DataType": "VARCHAR(100)", "Nullable": true } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "ForeignKeys": [ { "Name": "fk_child_parent", "Columns": "code,part", "RelatedTable": "parent", "RelatedColumns": "code,part" } ] }
            """);
        WriteFile("Tables", "wide.json", """
            { "Name": "wide", "RowFormat": "Dynamic", "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
            """);
        Deploy(deliverData: true, whatIf: true);
        Assert.That(RowFormat("child"), Is.Null, "a preview creates nothing");

        Deploy(deliverData: true);
        var again = Deploy(deliverData: true);

        Assert.Multiple(() =>
        {
            if (HasDelivery()) Assert.That(Rows(), Is.EqualTo("a=one, changed, c=three"), "a row changed, one removed, one added");
            Assert.That(Scalar($"SELECT CONCAT(character_maximum_length, '') FROM information_schema.columns WHERE table_schema = '{_db}' AND table_name = 'parent' AND column_name = 'name'")?.ToString(), Is.EqualTo("80"));
            Assert.That(Count($"SELECT COUNT(*) FROM information_schema.statistics WHERE table_schema = '{_db}' AND table_name = 'parent' AND index_name = 'ix_name'"), Is.EqualTo(1));
            Assert.That(Count($"SELECT COUNT(*) FROM information_schema.referential_constraints WHERE constraint_schema = '{_db}' AND constraint_name = 'fk_child_parent'"), Is.EqualTo(1));
            Assert.That(again.Audit.Where(r => !r.ObjectType.Equals("dataDelivery", StringComparison.OrdinalIgnoreCase) && r.Action != "downgraded").Select(r => $"{r.ObjectType} {r.ObjectName} {r.Action}"), Is.Empty, "a second deploy changes nothing");
        });
    }
}

[Category("DisposableServerMySQL")]
public class MySqlServerDefaultsDeployTests : ServerDefaultsDeploySharedTests
{
    protected override Platform Platform => Platform.MySQL;
    protected override string ConfigPrefix => "MySQL";
    protected override string RequirePrimaryKey => "sql_require_primary_key";
}

[Category("DisposableServerMariaDb")]
public class MariaDbServerDefaultsDeployTests : ServerDefaultsDeploySharedTests
{
    protected override Platform Platform => Platform.MariaDb;
    protected override string ConfigPrefix => "MariaDB";
    protected override string RequirePrimaryKey => "innodb_force_primary_key";
}
