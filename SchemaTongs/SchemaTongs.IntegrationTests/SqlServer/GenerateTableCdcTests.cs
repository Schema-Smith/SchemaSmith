// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Domain.SqlServer;
using Schema.IntegrationTests.SqlServer;
using Schema.Utility;
using static SchemaTongs.IntegrationTests.SqlServer.GenerateTableJsonTests;
using static SchemaTongs.IntegrationTests.SqlServer.GenerateTableXmlEquivalenceTests;

namespace SchemaTongs.IntegrationTests.SqlServer;

/// <summary>
/// Extraction of Change Data Capture settings, in both encodings. Apart from the other extraction tests because enabling
/// CDC can deadlock with another test process, so this runs after the engine's other processes.
/// </summary>
[Category("SqlServer")]
[Category("ServerGlobal")]
[TestFixture]
[NonParallelizable]
public class GenerateTableCdcTests
{
    private string _integrationDb = "";
    private string _connectionString;
    private string _testConnectionString;

    [OneTimeSetUp]
    public void OneTimeSetup()
    {
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        var connProps = ConnectionString.ReadProperties(config, "SqlServer:ConnectionProperties");
        _connectionString = ConnectionString.Build(Platform.SqlServer, config["SqlServer:Server"], "master", config["SqlServer:User"], config["SqlServer:Password"], config["SqlServer:Port"], connProps);
        _integrationDb = $"GenerateTableCdc_Test_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString()[..8]}";
        _testConnectionString = ConnectionString.Build(Platform.SqlServer, config["SqlServer:Server"], _integrationDb, config["SqlServer:User"], config["SqlServer:Password"], config["SqlServer:Port"], connProps);

        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"CREATE DATABASE [{_integrationDb}] COLLATE {ForeignCollation.For(cmd)};";
        cmd.ExecuteNonQuery();

        // A non-default filegroup for the #filegroups JSON/XML equivalence test below -- reuses the new
        // database's own data-file directory rather than assuming one.
        cmd.CommandText = $@"
DECLARE @v_DataPath NVARCHAR(500) = (SELECT LEFT(physical_name, LEN(physical_name) - CHARINDEX('\', REVERSE(physical_name)) + 1) FROM sys.master_files WHERE database_id = DB_ID('{_integrationDb}') AND file_id = 1);
ALTER DATABASE [{_integrationDb}] ADD FILEGROUP [FG_Test];
EXEC('ALTER DATABASE [{_integrationDb}] ADD FILE (NAME = ''FG_Test_1'', FILENAME = ''' + @v_DataPath + 'FG_Test_1.ndf'') TO FILEGROUP [FG_Test]');";
        cmd.ExecuteNonQuery();

        conn.ChangeDatabase(_integrationDb);
        ForgeKindler.KindleTheForge(cmd, Platform.SqlServer);

        CdcTestDatabase.Enable(cmd);

        // GenerateTableXml is not kindled yet (that is the later ForgeKindler encoding-aware wiring task);
        // create it from its resource so this equivalence test can exercise it directly. Via KindleOneFile so
        // the GO-batched idempotent create form (pre-2016 CREATE OR ALTER replacement) is split correctly.
        ForgeKindler.KindleOneFile(cmd, "SchemaSmith.GenerateTableXml.sql", Platform.SqlServer);

        conn.Close();
    }

    // #417: CdcFilegroup round-trips, and only when it says something -- a change table on the default
    // filegroup extracts no key, so existing CDC packages re-extract unchanged.
    [Test]
    public void ShouldExtractCdcFilegroup_OnlyWhenTheChangeTableIsOffTheDefault()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_testConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        // Each CDC enable writes server-wide job metadata and can lose a deadlock to another test process, so each is
        // its own retried statement; the table DDL runs once beforehand.
        cmd.CommandText = @"
CREATE TABLE dbo.CdcOnFgTest (Id INT NOT NULL PRIMARY KEY, Val INT NULL);
CREATE TABLE dbo.CdcOnDefaultTest (Id INT NOT NULL PRIMARY KEY, Val INT NULL);";
        cmd.ExecuteNonQuery();
        SqlServerDeadlockRetry.Execute(cmd, "EXEC sys.sp_cdc_enable_table @source_schema = N'dbo', @source_name = N'CdcOnFgTest', @role_name = NULL, @filegroup_name = N'FG_Test'");
        SqlServerDeadlockRetry.Execute(cmd, "EXEC sys.sp_cdc_enable_table @source_schema = N'dbo', @source_name = N'CdcOnDefaultTest', @role_name = NULL");

        var onFg = GenerateTable(cmd, "dbo", "CdcOnFgTest");
        var onDefaultJson = GenerateTableJson(cmd, "dbo", "CdcOnDefaultTest");

        Assert.Multiple(() =>
        {
            Assert.That(onFg.EnableCDC, Is.True);
            Assert.That(onFg.CdcFilegroup, Is.EqualTo("[FG_Test]"));
            Assert.That(onDefaultJson, Does.Contain("EnableCDC"));
            Assert.That(onDefaultJson, Does.Not.Contain("CdcFilegroup"), "a change table on the default filegroup must not gain a key");
        });

        conn.Close();
    }

    // #426: net changes round-trip from the newest capture instance, and only when ON -- OFF is what an unset value
    // deploys, so an existing CDC package re-extracts unchanged. CdcIndexName round-trips when the instance identifies
    // rows by a unique index, and only then: the primary key is what an unset value deploys.
    [Test]
    public void ShouldExtractCdcSupportsNetChanges_OnlyWhenOn_AndCdcIndexName_OnlyOffThePrimaryKey()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_testConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        // As above: table DDL once, then each CDC enable as its own retried statement.
        cmd.CommandText = @"
CREATE TABLE dbo.CdcNetOnTest (Id INT NOT NULL PRIMARY KEY, Val INT NULL);
CREATE TABLE dbo.CdcNetOffTest (Id INT NOT NULL PRIMARY KEY, Val INT NULL);
CREATE TABLE dbo.CdcNetUixTest (Id INT NOT NULL, Val INT NULL);
CREATE UNIQUE INDEX UX_CdcNetUixTest ON dbo.CdcNetUixTest (Id);
CREATE TABLE dbo.CdcIdxOnlyTest (Id INT NOT NULL PRIMARY KEY, Code INT NOT NULL, Val INT NULL);
CREATE UNIQUE INDEX UX_CdcIdxOnlyTest ON dbo.CdcIdxOnlyTest (Code);";
        cmd.ExecuteNonQuery();
        SqlServerDeadlockRetry.Execute(cmd, "EXEC sys.sp_cdc_enable_table @source_schema = N'dbo', @source_name = N'CdcNetOnTest', @role_name = NULL, @supports_net_changes = 1");
        SqlServerDeadlockRetry.Execute(cmd, "EXEC sys.sp_cdc_enable_table @source_schema = N'dbo', @source_name = N'CdcNetOffTest', @role_name = NULL, @supports_net_changes = 0");
        SqlServerDeadlockRetry.Execute(cmd, "EXEC sys.sp_cdc_enable_table @source_schema = N'dbo', @source_name = N'CdcNetUixTest', @role_name = NULL, @supports_net_changes = 1, @index_name = N'UX_CdcNetUixTest'");
        SqlServerDeadlockRetry.Execute(cmd, "EXEC sys.sp_cdc_enable_table @source_schema = N'dbo', @source_name = N'CdcIdxOnlyTest', @role_name = NULL, @supports_net_changes = 0, @index_name = N'UX_CdcIdxOnlyTest'");

        var on = GenerateTable(cmd, "dbo", "CdcNetOnTest");
        var offJson = GenerateTableJson(cmd, "dbo", "CdcNetOffTest");
        var uniqueIndex = GenerateTable(cmd, "dbo", "CdcNetUixTest");
        var indexOnly = GenerateTable(cmd, "dbo", "CdcIdxOnlyTest");

        Assert.Multiple(() =>
        {
            Assert.That(on.CdcSupportsNetChanges, Is.True);
            Assert.That(on.CdcIndexName, Is.Null, "an instance on the primary key must not gain a CdcIndexName");
            Assert.That(offJson, Does.Contain("EnableCDC"));
            Assert.That(offJson, Does.Not.Contain("CdcSupportsNetChanges"), "an instance with net changes off must not gain a key");
            Assert.That(offJson, Does.Not.Contain("CdcIndexName"));
            // Net changes on a unique index with no primary key: both are needed to redeploy it.
            Assert.That(uniqueIndex.CdcIndexName, Is.EqualTo("[UX_CdcNetUixTest]"));
            Assert.That(uniqueIndex.CdcSupportsNetChanges, Is.True);
            Assert.That(indexOnly.CdcIndexName, Is.EqualTo("[UX_CdcIdxOnlyTest]"), "the index is extracted without net changes too");
            Assert.That(indexOnly.CdcSupportsNetChanges, Is.Null);
        });

        conn.Close();
    }

    [Test]
    public void GenerateTableXml_CdcFilegroup_ExtractsSameModelAs_GenerateTableJson()
    {
        // #417: the legacy XML encoding must carry CdcFilegroup exactly as the JSON proc does, or a pre-2016
        // target's extraction would silently drop the placement.
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_testConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
CREATE TABLE dbo.XmlEquivCdcFg (Id INT NOT NULL PRIMARY KEY, Val INT NULL);
EXEC sys.sp_cdc_enable_table @source_schema = N'dbo', @source_name = N'XmlEquivCdcFg', @role_name = NULL, @filegroup_name = N'FG_Test';
";
        cmd.ExecuteNonQuery();

        var jsonModel = (SqlServerTable)PlatformDeserializer.DeserializeTable(GenerateTableJson(cmd, "dbo", "XmlEquivCdcFg"), Platform.SqlServer);
        var xmlModel = (SqlServerTable)PlatformDeserializer.DeserializeTable(
            ModelXmlSerializer.FromIngestXml(GenerateTableXml(cmd, "dbo", "XmlEquivCdcFg")), Platform.SqlServer);

        Assert.Multiple(() =>
        {
            Assert.That(jsonModel.CdcFilegroup, Is.EqualTo("[FG_Test]"));
            Assert.That(xmlModel.CdcFilegroup, Is.EqualTo("[FG_Test]"));
            Assert.That(NormalizeMinusExtensions(xmlModel), Is.EqualTo(NormalizeMinusExtensions(jsonModel)));
        });

        conn.Close();
    }

    [Test]
    public void GenerateTableXml_CdcSupportsNetChanges_ExtractsSameModelAs_GenerateTableJson()
    {
        // #426: the legacy XML encoding must carry net changes and CdcIndexName exactly as the JSON proc does.
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_testConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
CREATE TABLE dbo.XmlEquivCdcNet (Id INT NOT NULL PRIMARY KEY, Val INT NULL);
EXEC sys.sp_cdc_enable_table @source_schema = N'dbo', @source_name = N'XmlEquivCdcNet', @role_name = NULL, @supports_net_changes = 1;
CREATE TABLE dbo.XmlEquivCdcNetUix (Id INT NOT NULL, Val INT NULL);
CREATE UNIQUE INDEX UX_XmlEquivCdcNetUix ON dbo.XmlEquivCdcNetUix (Id);
EXEC sys.sp_cdc_enable_table @source_schema = N'dbo', @source_name = N'XmlEquivCdcNetUix', @role_name = NULL, @supports_net_changes = 1, @index_name = N'UX_XmlEquivCdcNetUix';
";
        cmd.ExecuteNonQuery();

        var jsonModel = (SqlServerTable)PlatformDeserializer.DeserializeTable(GenerateTableJson(cmd, "dbo", "XmlEquivCdcNet"), Platform.SqlServer);
        var xmlModel = (SqlServerTable)PlatformDeserializer.DeserializeTable(
            ModelXmlSerializer.FromIngestXml(GenerateTableXml(cmd, "dbo", "XmlEquivCdcNet")), Platform.SqlServer);
        var jsonUix = (SqlServerTable)PlatformDeserializer.DeserializeTable(GenerateTableJson(cmd, "dbo", "XmlEquivCdcNetUix"), Platform.SqlServer);
        var xmlUix = (SqlServerTable)PlatformDeserializer.DeserializeTable(
            ModelXmlSerializer.FromIngestXml(GenerateTableXml(cmd, "dbo", "XmlEquivCdcNetUix")), Platform.SqlServer);

        Assert.Multiple(() =>
        {
            Assert.That(jsonModel.CdcSupportsNetChanges, Is.True);
            Assert.That(xmlModel.CdcSupportsNetChanges, Is.True);
            Assert.That(NormalizeMinusExtensions(xmlModel), Is.EqualTo(NormalizeMinusExtensions(jsonModel)));
            Assert.That(xmlModel.CdcIndexName, Is.Null);
            Assert.That(xmlUix.CdcIndexName, Is.EqualTo("[UX_XmlEquivCdcNetUix]"));
            Assert.That(xmlUix.CdcSupportsNetChanges, Is.True);
            Assert.That(NormalizeMinusExtensions(xmlUix), Is.EqualTo(NormalizeMinusExtensions(jsonUix)));
        });

        conn.Close();
    }

    [OneTimeTearDown]
    public void TearDown()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        TestDatabaseDrop.Drop(cmd, _integrationDb);
        conn.Close();
    }
}
