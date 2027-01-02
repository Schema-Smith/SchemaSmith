// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

#nullable enable
using log4net;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Schema.DataAccess;
using Schema.Domain;
using Schema.IntegrationTests;
using Schema.Isolators;
using Schema.Utility;
using System;
using System.IO;
using System.Linq;

namespace SchemaQuench.IntegrationTests.Shared;

// #753: two templates of one product that put tables in the same database each dropped the other's tables as removed
// from the product, and the next template re-created them empty. A table belongs to the product while any of its
// templates declares it in that database.
public abstract class TemplatesSharingADatabaseSharedTests
{
    protected abstract Platform Platform { get; }
    protected abstract string ProductPlatform { get; }
    protected abstract string AdminDatabase { get; }
    protected abstract string IdentificationScript { get; }
    protected abstract string TableFileName(string table);
    protected abstract string TableJson(string table);
    protected abstract string Qualified(string table);
    protected abstract string CreateDatabaseSql(string db);
    protected virtual string DropDatabaseSql(string db) => $"DROP DATABASE IF EXISTS `{db}`";

    private readonly ILog _errorLog = Substitute.For<ILog>();
    private readonly ILog _progressLog = Substitute.For<ILog>();
    private readonly IEnvironment _environment = Substitute.For<IEnvironment>();

    protected string ProductName => $"SharedDb{ProductPlatform}";
    protected string Db { get; private set; } = "";
    private string _root = "";

    [SetUp]
    public void CreateDatabase()
    {
        // NUnit runs every test of a fixture on one instance.
        _identification.Clear();
        _createdBy = null;
        _otherCaseFolderFor = null;
        _matchesNothing = null;
        _mayMatchNothing = _withoutScript = false;
        _settingsOn.Clear();
        _noteColumnIn.Clear();
        _settingsOff.Clear();
        _gates.Clear();
        _columnsOfPb = null;
        _expectedExit = 0;
        Db = $"shareddb_{Guid.NewGuid():N}"[..20];
        _root = Path.Join(Path.GetTempPath(), $"SharedDb_{Guid.NewGuid():N}");
        Exec(AdminDatabase, CreateDatabaseSql(Db));
    }

    protected virtual void DropTheDatabase(string db)
    {
        // One statement per call: PostgreSQL refuses DROP DATABASE inside a multi-statement batch.
        foreach (var sql in DropDatabaseSql(db).Split(";\n")) Exec(AdminDatabase, sql);
    }

    [TearDown]
    public void DropDatabase()
    {
        try { DropTheDatabase(Db); }
        finally { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
    }

    [Test]
    public void ATableMovedToAnotherTemplate_KeepsItsRows_AndNeitherTemplateDropsTheOthersTables()
    {
        Deploy("v1", ("Main", ["p_a", "p_b"]));
        AddRow("p_a");
        AddRow("p_b");

        Deploy("v2", ("Main", ["p_a"]), ("Tenant", ["p_b"]));
        Assert.Multiple(() =>
        {
            Assert.That(Rows("p_b"), Is.EqualTo(1), "the moved table keeps its row");
            Assert.That(Rows("p_a"), Is.EqualTo(1), "the table that stayed keeps its row");
        });

        Deploy("v2", ("Main", ["p_a"]), ("Tenant", ["p_b"]));
        Assert.Multiple(() =>
        {
            Assert.That(Rows("p_b"), Is.EqualTo(1), "a later deploy leaves the moved table alone");
            Assert.That(Rows("p_a"), Is.EqualTo(1), "a later deploy leaves the other template's table alone");
        });
    }

    // Each template took what its own file leaves out as removed from the product: Main dropped the column only Tenant declares,
    // with its values, and Tenant added it again empty, on every deploy and with exit code 0.
    [Test]
    public void TwoTemplatesDeclaringOneTableDifferently_AreRefused_BeforeEitherChangesIt()
    {
        _noteColumnIn.Add("Tenant");
        Deploy("v1", ("Tenant", ["p_a"]));
        Exec(Db, $"INSERT INTO {Qualified("p_a")} (id, code, note) VALUES (1, 'keep me', 'and me')");
        _expectedExit = 2;

        Deploy("v2", ("Main", ["p_a"]), ("Tenant", ["p_a"]));

        Assert.Multiple(() =>
        {
            Assert.That(Scalar(Db, $"SELECT note FROM {Qualified("p_a")}"), Is.EqualTo("and me"), "the column only Tenant declares keeps its value");
            Assert.That(ErrorsNaming("p_a"), Has.Some.Contains(Path.Join("Templates", "Main", "Tables")).And.Some.Contains(Path.Join("Templates", "Tenant", "Tables")), "the refusal names both files");
        });
    }

    // Tenant's columns go just the same when only Main is run.
    [Test]
    public void ARunScopedToOneTemplate_IsRefusedForATableTheOtherDeclaresDifferently()
    {
        _noteColumnIn.Add("Tenant");
        Deploy("v1", ("Tenant", ["p_a"]));
        Exec(Db, $"INSERT INTO {Qualified("p_a")} (id, code, note) VALUES (1, 'keep me', 'and me')");
        _expectedExit = 2;

        Deploy("v2", templates: ["Main"], ("Main", ["p_a"]), ("Tenant", ["p_a"]));

        Assert.That(Scalar(Db, $"SELECT note FROM {Qualified("p_a")}"), Is.EqualTo("and me"));
    }

    [Test]
    public void TwoTemplatesDeclaringOneTableDifferently_Deploy_WhenTheSettingsKeepWhatOneLeavesOut()
    {
        _noteColumnIn.Add("Tenant");
        _settingsOff.AddRange(["DropColumnsRemovedFromProduct", "DropIndexesRemovedFromProduct"]);
        Deploy("v1", ("Main", ["p_a"]), ("Tenant", ["p_a"]));
        Exec(Db, $"INSERT INTO {Qualified("p_a")} (id, code, note) VALUES (1, 'keep me', 'and me')");

        Deploy("v1", ("Main", ["p_a"]), ("Tenant", ["p_a"]));

        Assert.That(Scalar(Db, $"SELECT note FROM {Qualified("p_a")}"), Is.EqualTo("and me"));
    }

    [Test]
    public void TwoTemplatesDeclaringOneTableAlike_DeployAgainAndAgain()
    {
        Deploy("v1", ("Main", ["p_a"]), ("Tenant", ["p_a"]));
        AddRow("p_a");

        Deploy("v1", ("Main", ["p_a"]), ("Tenant", ["p_a"]));

        Assert.That(Rows("p_a"), Is.EqualTo(1));
    }

    [Test]
    public void TwoTemplatesDeclaringOneTableDifferently_Deploy_WhenOnlyOneDeclarationApplies()
    {
        _noteColumnIn.Add("Tenant");
        _gates["Main"] = "1 = 0";
        _gates["Tenant"] = "1 = 1";
        Deploy("v1", ("Main", ["p_a"]), ("Tenant", ["p_a"]));
        Exec(Db, $"INSERT INTO {Qualified("p_a")} (id, code, note) VALUES (1, 'keep me', 'and me')");

        Deploy("v1", ("Main", ["p_a"]), ("Tenant", ["p_a"]));

        Assert.That(Scalar(Db, $"SELECT note FROM {Qualified("p_a")}"), Is.EqualTo("and me"));
    }

    // Such a table was taken for one the package no longer declares, or for one whose columns it no longer declares.
    [TestCase("missing")]
    [TestCase("empty")]
    public void ATableFileWithoutColumns_IsRefused_BeforeAnyTableChanges(string columns)
    {
        Deploy("v1", ("Main", ["p_a", "p_b"]));
        AddRow("p_b");
        _columnsOfPb = columns;
        _noteColumnIn.Add("Main");
        _expectedExit = 2;

        Deploy("v2", ("Main", ["p_a", "p_b"]));

        Assert.Multiple(() =>
        {
            Assert.That(Scalar(Db, $"SELECT code FROM {Qualified("p_b")}"), Is.Not.Null, "the table keeps its columns and rows");
            Assert.That(ErrorsNaming("declares no columns"), Has.Some.Contains("p_b"));
            Assert.That(() => Scalar(Db, $"SELECT COUNT(note) FROM {Qualified("p_a")}"), Throws.Exception, "the other table did not change either");
        });
    }

    // Linux keeps the two folders apart, and the table in the second one was dropped as no longer declared.
    [Test]
    public void ATableWhoseFolderIsSpelledInAnotherCase_KeepsItsRows()
    {
        Deploy("v1", ("Main", ["p_a", "p_b"]));
        AddRow("p_b");
        _otherCaseFolderFor = "p_b";

        Deploy("v2", ("Main", ["p_a", "p_b"]));

        Assert.That(Rows("p_b"), Is.EqualTo(1));
    }

    [Test]
    public void ATableNoTemplateDeclaresAnyMore_IsStillDropped()
    {
        Deploy("v1", ("Main", ["p_a"]), ("Tenant", ["p_b"]));

        Deploy("v2", ("Main", ["p_a"]), ("Tenant", []));

        Assert.Multiple(() =>
        {
            Assert.That(TableExists("p_b"), Is.False, "removed from every template, the table goes");
            Assert.That(TableExists("p_a"), Is.True);
        });
    }

    // A template with no table runs no table step: an empty Tables folder is also what a scripts-only package looks like, so
    // dropping there could drop every table the product owns. The table stays, and the run says so in one line.
    [Test]
    public void ThePackagesLastTableRemoved_IsKept_AndTheRunNamesIt()
    {
        Deploy("v1", ("Main", ["p_a"]));

        Deploy("v2", ("Main", []));

        var warnings = WarningsNaming("declares no table");
        Assert.Multiple(() =>
        {
            Assert.That(TableExists("p_a"), Is.True, "a template with no table drops nothing");
            Assert.That(warnings, Has.Count.EqualTo(1), "one line for the run");
            Assert.That(warnings.FirstOrDefault() ?? "", Does.Contain("p_a").And.Contain("Template Main"), "the line names the table it left");
        });
    }

    // With no checkpoint directory set, the clean-up asked a fresh checkpoint manager, which knew no target, so every clean
    // run left its targets' files in the temp folder.
    [Test]
    public void ACleanDeploy_LeavesNoCheckpointFileForItsTarget()
    {
        Deploy("v1", ("Main", ["p_a"]));

        var folder = Schema.Checkpointing.FileCheckpointManager.DefaultDirectory;
        var left = Directory.Exists(folder) ? Directory.GetFiles(folder, $"{ProductName}.*{Db}*") : [];
        Assert.That(left, Is.Empty, "a clean run removes its own targets' checkpoints");
    }

    [Test]
    public void ATemplateThatNeverHeldATable_SaysNothingAboutTables()
    {
        Deploy("v1", ("Main", []));

        Assert.That(WarningsNaming("declares no table"), Is.Empty);
    }

    protected System.Collections.Generic.List<string> WarningsNaming(string text) =>
        _progressLog.ReceivedCalls().Where(c => c.GetMethodInfo().Name == "Warn")
            .Select(c => c.GetArguments()[0]?.ToString() ?? "").Where(m => m.Contains(text, StringComparison.Ordinal)).ToList();

    [Test]
    public void ARunScopedToOneTemplate_LeavesTheOtherTemplatesTables()
    {
        Deploy("v1", ("Main", ["p_a"]), ("Tenant", ["p_b"]));
        AddRow("p_b");

        Deploy("v1", templates: ["Main"], ("Main", ["p_a"]), ("Tenant", ["p_b"]));

        Assert.That(Rows("p_b"), Is.EqualTo(1), "a run that deploys only Main must not drop Tenant's table");
    }

    [Test]
    public void ARequiredTemplateThatMatchesNoDatabase_KeepsItsRows_InEitherOrder([Values("Main", "Tenant")] string first)
    {
        Deploy("v1", ("Main", ["p_a"]), ("Tenant", ["p_b"]));
        AddRow("p_b");
        _matchesNothing = "Tenant";
        _expectedExit = 2;

        Deploy("v2", first == "Main" ? [("Main", ["p_a"]), ("Tenant", ["p_b"])] : [("Tenant", ["p_b"]), ("Main", ["p_a"])]);

        Assert.That(TableExists("p_b") ? Rows("p_b") : -1, Is.EqualTo(1), "the package still declares the table");
        Assert.That(WarningsNaming("matched no database"), Has.Count.EqualTo(1), "the run says what it kept, once");
    }

    // Such a deploy exits 0, so nobody looks for what it dropped.
    [TestCase("Main", "matches nothing")]
    [TestCase("Tenant", "matches nothing")]
    [TestCase("Main", "no script")]
    public void ATemplateThatMayMatchNoDatabase_KeepsItsRows_AndTheRunNamesTheTable(string first, string why)
    {
        Deploy("v1", ("Main", ["p_a"]), ("Tenant", ["p_b"]));
        AddRow("p_b");
        _matchesNothing = "Tenant";
        _mayMatchNothing = true;
        _withoutScript = why == "no script";
        // p_c was never deployed: there is nothing of it to keep.
        (string, string[])[] layout = first == "Main" ? [("Main", ["p_a"]), ("Tenant", ["p_b", "p_c"])] : [("Tenant", ["p_b", "p_c"]), ("Main", ["p_a"])];

        _settingsOn.Add("WhatIfONLY");
        Deploy("v2", layout);
        Assert.That(WarningsNaming("matched no database"), Has.Count.EqualTo(1).And.All.Contains("p_b"), "the preview says it too");
        _settingsOn.Clear();
        Deploy("v2", layout);

        Assert.Multiple(() =>
        {
            Assert.That(TableExists("p_b") ? Rows("p_b") : -1, Is.EqualTo(1), "the package still declares the table");
            Assert.That(WarningsNaming("matched no database"), Has.Count.EqualTo(1).And.All.Contains("p_b").And.All.Contains(Db).And.All.Not.Contains("p_c"));
        });

        // What the warning says to do.
        Deploy("v3", ("Main", ["p_a"]), ("Tenant", []));
        Assert.That(TableExists("p_b"), Is.False, "no template declares it any more");
        Assert.That(WarningsNaming("matched no database"), Is.Empty);
    }

    // With the setting off the table stays whatever the other template matches.
    [Test]
    public void ATemplateThatMayMatchNoDatabase_IsNotWarnedOf_WhenNothingIsDroppedAnyway()
    {
        Deploy("v1", ("Main", ["p_a"]), ("Tenant", ["p_b"]));
        MayMatchNothing("Tenant");
        _settingsOff.Add("DropTablesRemovedFromProduct");

        Deploy("v2", ("Main", ["p_a"]), ("Tenant", ["p_b"]));

        Assert.That((TableExists("p_b"), WarningsNaming("matched no database").Count), Is.EqualTo((true, 0)));
    }

    // A product whose tenants do not exist yet: every deploy is like this, and --ExitNonZeroOnWarning has to stay usable.
    [Test]
    public void ATemplateThatMayMatchNoDatabase_AndHasNothingThere_IsNotWarnedOf()
    {
        _matchesNothing = "Tenant";
        _mayMatchNothing = true;

        Deploy("v1", ("Main", ["p_a"]), ("Tenant", ["p_b"]));

        Assert.That(WarningsNaming("matched no database"), Is.Empty);
    }

    // In quotes the token's text compares unequal to everything: the table came off the declared list and was dropped.
    [Test]
    public void ATableWhoseExpressionUsesAnUndefinedToken_KeepsItsRows_AndTheDeployNamesTheToken()
    {
        Deploy("v1", ("Main", ["p_a", "p_b"]));
        AddRow("p_a");
        _gates["Main"] = "'{{ReproEnv}}' = 'prod'";
        _expectedExit = 2;

        Deploy("v2", ("Main", ["p_a", "p_b"]));

        Assert.Multiple(() =>
        {
            Assert.That(TableExists("p_a") ? Rows("p_a") : -1, Is.EqualTo(1), "nothing says that the table should go");
            Assert.That(ErrorsNaming("{{ReproEnv}}"), Has.Some.Contains(TableFileName("p_a")).And.Some.Contains(TableFileName("p_b")), "each file that uses the token is named");
        });
    }

    // Course 7's registry layout: Main creates the database, and Tenant reads its databases from it. Before Tenant could be
    // listed again after Main deployed, a SQL Server deploy failed to reach the database Main had just created, and every
    // engine warned that Tenant's databases could not be listed.
    [Test]
    public void ATemplateIdentifiedFromADatabaseAnEarlierTemplateCreates_Deploys_WithoutAWarning()
    {
        DropTheDatabase(Db);
        _identification["Tenant"] = (CurrentDatabaseScript, Db);
        _createdBy = ("Main", Db);

        Deploy("v1", ("Main", ["p_a"]), ("Tenant", ["p_b"]));

        Assert.Multiple(() =>
        {
            Assert.That(TableExists("p_a"), Is.True, "Main created the database and deployed to it");
            Assert.That(TableExists("p_b"), Is.True, "Tenant found the database Main created and deployed to it");
            _progressLog.DidNotReceive().Warn(Arg.Is<object>(m => m.ToString()!.Contains("could not be listed")));
        });
    }

    // SqlClient replayed the failed open to the next one for up to a minute, so a template could not reach a database
    // another template had created a moment after it had been looked for.
    [Test]
    public void ADatabaseLookedForBeforeItExisted_IsReachedOnceItIsCreated()
    {
        DropTheDatabase(Db);
        _identification["Tenant"] = (CurrentDatabaseScript, Db);
        var package = WritePackage("v1", ("Tenant", ["p_b"]));

        lock (FactoryContainer.SharedLockObject)
        {
            FactoryContainer.Register(_environment);
            LogFactory.Register("ErrorLog", _errorLog);
            LogFactory.Register("ProgressLog", _progressLog);
            var config = FactoryContainer.Resolve<IConfigurationRoot>();
            TemplateTargetsTestSupport.ClearTargetFilters(config);
            TemplateTargetsTestSupport.ClearTemplateTargets(config);
            config["SchemaPackagePath"] = package;
            try
            {
                Assert.That(new ProductQuench().RunPreFlight(previewTargets: true), Is.False, "the database does not exist yet");
                Exec(AdminDatabase, CreateDatabaseSql(Db));
                var again = new ProductQuench();
                Assert.That(again.RunPreFlight(previewTargets: true), Is.True, "the database exists now");
            }
            finally
            {
                config["SchemaPackagePath"] = string.Empty;
                LogFactory.Clear();
                FactoryContainer.Unregister<IEnvironment>();
            }
        }
    }

    protected abstract string CurrentDatabaseScript { get; }

    protected void ExpectExit(int code) => _expectedExit = code;

    protected void SettingsOn(params string[] names)
    {
        _settingsOn.Clear();
        _settingsOn.AddRange(names);
    }

    protected void MayMatchNothing(string template) => (_matchesNothing, _mayMatchNothing) = (template, true);

    private readonly System.Collections.Generic.Dictionary<string, (string Script, string Database)> _identification = new();
    private (string Template, string Database)? _createdBy;
    private readonly System.Collections.Generic.List<string> _settingsOff = [];
    private string? _otherCaseFolderFor;
    private string? _matchesNothing;
    private bool _mayMatchNothing;
    private bool _withoutScript;
    private readonly System.Collections.Generic.List<string> _settingsOn = [];
    private readonly System.Collections.Generic.HashSet<string> _noteColumnIn = [];
    private readonly System.Collections.Generic.Dictionary<string, string> _gates = [];
    private string? _columnsOfPb;
    private int _expectedExit;

    private string TableJsonIn(string template, string table)
    {
        var json = Newtonsoft.Json.Linq.JObject.Parse(TableJson(table));
        if (_noteColumnIn.Contains(template))
        {
            var columns = (Newtonsoft.Json.Linq.JArray)json["Columns"]!;
            var note = columns[1].DeepClone();
            note["Name"] = note["Name"]!.ToString().Replace("code", "note");
            columns.Add(note);
        }
        if (table == "p_b" && _columnsOfPb == "missing") json.Remove("Columns");
        if (table == "p_b" && _columnsOfPb == "empty") json["Columns"] = new Newtonsoft.Json.Linq.JArray();
        if (_gates.TryGetValue(template, out var gate)) json["ShouldApplyExpression"] = gate;
        return json.ToString();
    }

    private System.Collections.Generic.List<string> ErrorsNaming(string text) =>
        _progressLog.ReceivedCalls().Where(c => c.GetMethodInfo().Name == "Error").Select(c => c.GetArguments()[0]?.ToString() ?? "").Where(m => m.Contains(text, StringComparison.Ordinal)).ToList();

    protected void Deploy(string version, params (string Template, string[] Tables)[] layout) => Deploy(version, [], layout);

    protected void Deploy(string version, string[] templates, params (string Template, string[] Tables)[] layout)
    {
        var package = WritePackage(version, layout);

        lock (FactoryContainer.SharedLockObject)
        {
            _progressLog.ClearReceivedCalls();
            _errorLog.ClearReceivedCalls();
            _environment.ClearReceivedCalls();
            FactoryContainer.Register(_environment);
            LogFactory.Register("ErrorLog", _errorLog);
            LogFactory.Register("ProgressLog", _progressLog);
            Schema.Checkpointing.FileCheckpointManager.GetFromFactory().DeleteCheckpoints(ProductName);
            var config = FactoryContainer.Resolve<IConfigurationRoot>();
            TemplateTargetsTestSupport.ClearTargetFilters(config);
            TemplateTargetsTestSupport.ClearTemplateTargets(config);
            for (var i = 0; i < templates.Length; i++) config[$"Target:Templates:{i}"] = templates[i];
            if (_createdBy is var (creator, database))
            {
                config[$"Target:TemplateTargets:{creator}:Databases:0"] = database;
                config[$"Target:TemplateTargets:{creator}:CreateIfMissing"] = "true";
            }
            config["SchemaPackagePath"] = package;
            foreach (var (name, value) in Settings) config[name] = value;
            foreach (var name in _settingsOff) config[name] = "false";
            foreach (var name in _settingsOn) config[name] = "true";
            try
            {
                Program.Main([]);
                if (_expectedExit == 0) _environment.DidNotReceive().Exit(Arg.Is<int>(code => code != 0));
                else _environment.Received().Exit(_expectedExit);
            }
            finally
            {
                TemplateTargetsTestSupport.ClearTargetFilters(config);
                TemplateTargetsTestSupport.ClearTemplateTargets(config);
                foreach (var name in Settings.Select(s => s.Name).Concat(_settingsOff).Concat(_settingsOn)) config[name] = null;
                config["SchemaPackagePath"] = string.Empty;
                LogFactory.Clear();
                FactoryContainer.Unregister<IEnvironment>();
            }
        }
    }

    protected virtual (string Name, string Value)[] Settings => [];

    protected virtual void WriteMore(string template, string templateFolder) { }

    protected System.Collections.Generic.List<string> ProgressNaming(string text) =>
        _progressLog.ReceivedCalls().Where(c => c.GetMethodInfo().Name is "Info" or "Warn")
            .Select(c => c.GetArguments()[0]?.ToString() ?? "").Where(m => m.Contains(text, StringComparison.Ordinal)).ToList();

    private string WritePackage(string version, params (string Template, string[] Tables)[] layout)
    {
        var package = Path.Join(_root, version);
        if (Directory.Exists(package)) Directory.Delete(package, true);
        foreach (var (template, tables) in layout)
        {
            var folder = Path.Join(package, "Templates", template, "Tables");
            Directory.CreateDirectory(folder);
            var identification = template == _matchesNothing && _withoutScript ? "" : template == _matchesNothing ? "SELECT 'x' FROM (SELECT 1 AS a) z WHERE 1 = 0" : _identification.TryGetValue(template, out var own)
                ? $$"""{{own.Script}}", "IdentificationDatabase": "{{own.Database}}"""
                : IdentificationScript;
            File.WriteAllText(Path.Join(package, "Templates", template, "Template.json"),
                $$"""{ "Name": "{{template}}", "DatabaseIdentificationScript": "{{identification}}", "RequireAtLeastOneTarget": {{(template == _matchesNothing && _mayMatchNothing ? "false" : "true")}}, "ScriptFolders": [] }""");
            foreach (var table in tables)
            {
                var place = table == _otherCaseFolderFor ? Path.Join(package, "Templates", template, "tables") : folder;
                Directory.CreateDirectory(place);
                File.WriteAllText(Path.Join(place, TableFileName(table)), TableJsonIn(template, table));
            }
            WriteMore(template, Path.Join(package, "Templates", template));
        }
        File.WriteAllText(Path.Join(package, "Product.json"),
            $$"""
            { "Name": "{{ProductName}}", "Platform": "{{ProductPlatform}}", "ValidationScript": "SELECT 1",
              "TemplateOrder": [{{string.Join(", ", layout.Select(l => $"\"{l.Template}\""))}}], "ScriptFolders": [],
              "ScriptTokens": { "ShareDB": "{{Db}}" } }
            """);
        return package;
    }

    protected void AddRow(string table) => Exec(Db, $"INSERT INTO {Qualified(table)} (id, code) VALUES (1, 'keep me')");

    protected int Rows(string table) => Convert.ToInt32(Scalar(Db, $"SELECT COUNT(*) FROM {Qualified(table)}"));

    // INFORMATION_SCHEMA.TABLES is per database on SQL Server and PostgreSQL, and server-wide on the MySQL family. Written in
    // upper case: a case-sensitive SQL Server knows the view and its columns only by that name, and the others fold it.
    protected bool TableExists(string table) =>
        Convert.ToInt32(Scalar(Db, $"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = '{table}' AND {DatabaseColumn} = '{Db}'")) > 0;

    protected abstract string DatabaseColumn { get; }

    protected object? Scalar(string database, string sql)
    {
        using var conn = Open(database);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    protected void Exec(string database, string sql)
    {
        using var conn = Open(database);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    protected System.Data.IDbConnection Open(string database)
    {
        var config = FactoryContainer.Resolve<IConfigurationRoot>();
        var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(ConnectionString.Build(Platform, config["Target:Server"], database,
            config["Target:User"], config["Target:Password"], config["Target:Port"], ConnectionString.ReadProperties(config, "Target:ConnectionProperties")));
        conn.Open();
        return conn;
    }
}
