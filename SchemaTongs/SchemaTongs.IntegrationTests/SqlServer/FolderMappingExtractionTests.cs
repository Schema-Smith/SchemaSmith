// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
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

/// <summary>
/// FolderMapping renames a default folder. A new package's Template.json was written with the default folders before the
/// mapping was read, so the template's folder won and no mapping took effect on a new package.
/// <para>Uses its own database: extraction reads every object in the source.</para>
/// </summary>
[Category("SqlServer")]
[NonParallelizable]
public class FolderMappingExtractionTests
{
    private const string TemplateName = "Main";

    private string _db = "";
    private string _masterConnectionString = "";
    private string _tempProductPath;

    [OneTimeSetUp]
    public void OneTimeSetup()
    {
        var config = ConfigHelper.GetAppSettingsAndUserSecrets("test", null);
        var connProps = ConnectionString.ReadProperties(config, "SqlServer:ConnectionProperties");
        _masterConnectionString = ConnectionString.Build(Platform.SqlServer, config["SqlServer:Server"], "master",
            config["SqlServer:User"], config["SqlServer:Password"], config["SqlServer:Port"], connProps);
        _db = $"TongsFolders_{Guid.NewGuid():N}"[..30];
        using var conn = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(_masterConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        cmd.CommandText = $"CREATE DATABASE [{_db}]";
        cmd.ExecuteNonQuery();
        conn.ChangeDatabase(_db);
        cmd.CommandText = "CREATE VIEW dbo.MappedView AS SELECT 1 AS One";
        cmd.ExecuteNonQuery();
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
            try { Directory.Delete(_tempProductPath, recursive: true); }
            catch (IOException) { /* best effort - temp cleanup */ }
        }
    }

    [Test]
    public void ANewPackage_ExtractsIntoTheMappedFolder_AndItsTemplateDeclaresIt()
    {
        _tempProductPath = Path.Join(Path.GetTempPath(), $"SchemaTongsFolders_{Guid.NewGuid():N}");

        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Clear();
            LogFactory.Clear();
            FactoryContainer.Register<IConfigurationRoot>(BuildConfig());
            FactoryContainer.Register(Substitute.For<IEnvironment>());
            LogFactory.Register("ErrorLog", Substitute.For<ILog>());
            LogFactory.Register("ProgressLog", Substitute.For<ILog>());
            try
            {
                new global::SchemaTongs.SchemaTongs(Platform.SqlServer).CastTemplate();

                var template = Path.Join(_tempProductPath, "Templates", TemplateName);
                var loaded = JsonHelper.Load<Template>(Path.Join(template, "Template.json"));
                Assert.Multiple(() =>
                {
                    Assert.That(Directory.GetFiles(Path.Join(template, "DatabaseViews"), "*MappedView*.sql"), Has.Length.EqualTo(1),
                        "the view is extracted into the mapped folder");
                    Assert.That(Directory.Exists(Path.Join(template, "Views")), Is.False, "the default folder is not created beside it");
                    Assert.That(loaded.ScriptFolders.Single(f => f.ObjectType == ScriptObjectType.Views).FolderPath, Is.EqualTo("DatabaseViews"),
                        "the template declares the mapped folder, so the deploy reads it");
                });
            }
            finally
            {
                FactoryContainer.Clear();
                LogFactory.Clear();
            }
        }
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
            ["Product:Path"] = _tempProductPath,
            ["Product:Name"] = "FolderMappingProductSs",
            ["Template:Name"] = TemplateName,
            ["FolderMapping:Views"] = "DatabaseViews",
            ["ShouldCast:ValidateScripts"] = "false"
        };
        foreach (var kv in ConnectionString.ReadProperties(root, "SqlServer:ConnectionProperties"))
            values[$"Source:ConnectionProperties:{kv.Key}"] = kv.Value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }
}
