// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using log4net;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;

namespace SchemaTongs.UnitTests;

// Every place an extraction writes Template.json back read it as the base type, so a SQL Server template's ServerToQuench
// was dropped and the next deploy went to the primary servers. Each place, driven on its own, keeps it.
[TestFixture]
[NonParallelizable]
public class TemplateWriteBackTests
{
    private string _product = "", _template = "";
    private string TemplateFile => Path.Join(_template, "Template.json");

    [SetUp]
    public void ASqlServerTemplateForTheSecondaryServers()
    {
        _product = Path.Join(Path.GetTempPath(), $"TemplateWriteBack_{Guid.NewGuid():N}");
        _template = Path.Join(_product, "Templates", "Main");
        Directory.CreateDirectory(_template);
    }

    [TearDown]
    public void RemoveIt()
    {
        if (Directory.Exists(_product)) Directory.Delete(_product, true);
        FactoryContainer.Clear();
        LogFactory.Clear();
    }

    private void Template(string scriptFolders) => File.WriteAllText(TemplateFile,
        $$"""{ "Name": "Main", "DatabaseIdentificationScript": "SELECT 'db'", "ServerToQuench": "Secondary", "ScriptFolders": [ {{scriptFolders}} ] }""");

    private JObject Written() => JObject.Parse(File.ReadAllText(TemplateFile));

    private void Run(Action<SchemaTongs> site)
    {
        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Clear();
            LogFactory.Clear();
            FactoryContainer.Register<IConfigurationRoot>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>()).Build());
            LogFactory.Register("ProgressLog", Substitute.For<ILog>());
            LogFactory.Register("ErrorLog", Substitute.For<ILog>());
            var tongs = new SchemaTongs(Platform.SqlServer);
            typeof(SchemaTongs).GetField("_productPath", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(tongs, _product);
            tongs.SetTemplatePath(_template);
            site(tongs);
        }
    }

    private static void Call(SchemaTongs tongs, string method, params object[] args) =>
        typeof(SchemaTongs).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(tongs, args);

    private void AssertKept(string addedFolder)
    {
        var written = Written();
        Assert.Multiple(() =>
        {
            Assert.That(((JArray)written["ScriptFolders"]!).Select(f => (string)f["FolderPath"]), Has.Member(addedFolder), "the site did not write the file back");
            Assert.That((string)written["ServerToQuench"], Is.EqualTo("Secondary"), "ServerToQuench was lost");
        });
    }

    [Test]
    public void ResolvingFolderMappings_KeepsServerToQuench()
    {
        Template("");

        Run(tongs => tongs.ResolveFolderMappings());

        AssertKept("Views");
    }

    [Test]
    public void RegisteringASettingsFolder_KeepsServerToQuench()
    {
        Template("""{ "FolderPath": "Views", "QuenchSlot": "Objects", "ObjectType": "Views" }""");

        Run(tongs => Call(tongs, "RegisterSettingsFolder", false, "Database Settings"));

        AssertKept("Database Settings");
    }

    [Test]
    public void DeclaringAFolderWrittenOnUse_KeepsServerToQuench()
    {
        Template("""{ "FolderPath": "Views", "QuenchSlot": "Objects", "ObjectType": "Views" }""");

        Run(tongs => Call(tongs, "DeclareFolderWrittenOnUse", ScriptObjectType.SecurityPolicies, Path.Join(_template, "Security Policies")));

        Assert.That((string)Written()["ServerToQuench"], Is.EqualTo("Secondary"), "ServerToQuench was lost");
        Assert.That(((JArray)Written()["ScriptFolders"]!).Count, Is.EqualTo(2), "the site did not write the file back");
    }

    [Test]
    public void AddingThePrerequisitesFolder_KeepsServerToQuench()
    {
        Template("""{ "FolderPath": "Views", "QuenchSlot": "Objects", "ObjectType": "Views" }""");

        Run(tongs => Call(tongs, "EnsurePrerequisitesFolder"));

        AssertKept(Schema.Domain.Template.PrerequisitesFolder);
    }

    // A folder written before folders carried their object type is given it, and the file written back.
    [Test]
    public void UpgradingAnOlderTemplatesFolders_KeepsServerToQuench()
    {
        Template("""{ "FolderPath": "Views", "QuenchSlot": "Objects" }""");

        Run(_ => RepositoryHelper.UpdateOrInitTemplate(_product, "Main", "db", Platform.SqlServer));

        Assert.Multiple(() =>
        {
            Assert.That((string)Written()["ScriptFolders"]![0]!["ObjectType"], Is.EqualTo("Views"), "the site did not write the file back");
            Assert.That((string)Written()["ServerToQuench"], Is.EqualTo("Secondary"), "ServerToQuench was lost");
        });
    }
}
