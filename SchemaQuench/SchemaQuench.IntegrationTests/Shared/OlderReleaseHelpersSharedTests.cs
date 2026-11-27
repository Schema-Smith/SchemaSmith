// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// This version over the helpers SchemaSmith 2.8.0 left in a database: its tables, routines and kindle stamp exactly as
/// the released 2.8.0 kindle created them (Fixtures/OlderRelease/2.8.0, captured from that release), in a database of
/// the fixture's own. A run without kindling that uses the helpers refuses them with its own message; a data fix runs
/// on them; a deploy with kindling on brings them up to date (in a second such database, so the first stays 2.8.0's).
/// </summary>
public abstract class OlderReleaseHelpersSharedTests : ObjectScriptDeployFixture
{
    private readonly string _database = "older28_" + Guid.NewGuid().ToString("N")[..10];
    private readonly string _password = "Df!" + Guid.NewGuid().ToString("N")[..20];
    private string _releasedStamp;

    protected override string MainDb => _database;
    protected override string ProductName => "OlderRelease";
    protected string Database => _database;
    protected string LeastPrivilegeLogin { get; } = "df28_" + Guid.NewGuid().ToString("N")[..8];

    /// <summary>The engine's own database for creating and dropping the fixture's (master, postgres, information_schema).</summary>
    protected abstract string ServerDatabase { get; }
    protected abstract string FixtureFile { get; }
    protected abstract string TableJson(string table, params string[] columns);
    protected abstract string TableFileName(string table);
    /// <summary>Counts the table in <paramref name="database"/>, run on a connection to that database.</summary>
    protected abstract string TableCountSql(string database, string table);
    /// <summary>Reads the kindle stamp in <paramref name="database"/>, run on a connection to that database.</summary>
    protected abstract string StampSql(string database);
    /// <summary>Creates the documented least-privilege data fix account (datafix-role-grants.md) on the fixture's database.</summary>
    protected abstract void CreateLeastPrivilegeAccount(string password);
    /// <summary>Drops the account (server level), after the database is gone.</summary>
    protected abstract string DropLeastPrivilegeAccountSql { get; }
    /// <summary>Splits the captured script into the statements its engine's client would send.</summary>
    protected abstract IEnumerable<string> Statements(string script);
    /// <summary>A view returning <paramref name="value"/> as x, in the product schema.</summary>
    protected abstract string ViewScript(string view, int value);

    private const string Table = "older_t";
    private const string Folders = """{ "FolderPath": "Before", "QuenchSlot": "Before" }, { "FolderPath": "Views", "QuenchSlot": "Objects", "ObjectType": "Views" }""";
    private const string View = "older_v";
    private const string WarningsFail = "--ExitNonZeroOnWarning";
    private static readonly Dictionary<string, string> NoKindle = new() { ["KindleTheForge"] = "false" };

    /// <summary>
    /// The server the fixture was captured on, or newer. 2.8.0's kindle adapts its routines to the server's version, so an
    /// older server would have been given different helpers, and the captured ones may not even create there (collations,
    /// session settings and syntax the floor versions lack).
    /// </summary>
    protected abstract bool ServerTakesTheCapture(IDbConnection admin, out string serverVersion);
    protected abstract string CapturedOn { get; }

    protected override void BeforeConnecting()
    {
        using (var admin = Open(ServerDatabase))
            if (!ServerTakesTheCapture(admin, out var version))
                Assert.Ignore($"The 2.8.0 helpers were captured on {CapturedOn}; this server is {version}, which 2.8.0 would have kindled differently.");
        CreateReleasedDatabase(_database);
    }

    [OneTimeSetUp]
    public void TheReleasedHelpers()
    {
        _releasedStamp = Read(_database, StampSql(_database));
        Exec($"CREATE TABLE {FixTable} (marker VARCHAR(20) NOT NULL)");
        WritePackage(Folders, "Before", "Views");
        WriteFile("Tables", TableFileName(Table), TableJson(Table, "a"));
    }

    [OneTimeTearDown]
    public void DropTheDatabase()
    {
        DropDatabase(_database);
        using var admin = Open(ServerDatabase);
        Run(admin, DropLeastPrivilegeAccountSql);
    }

    // A database holding what the released 2.8.0 kindle left, from the captured script.
    private void CreateReleasedDatabase(string database)
    {
        using (var admin = Open(ServerDatabase))
            Run(admin, $"CREATE DATABASE {Quote(database)}");
        var script = File.ReadAllText(Path.Join(TestContext.CurrentContext.TestDirectory, "Fixtures", "OlderRelease", "2.8.0", FixtureFile), Encoding.UTF8);
        try
        {
            using var db = Open(database);
            foreach (var statement in Statements(script))
                Run(db, statement);
        }
        catch (System.Data.Common.DbException)
        {
            // A setup that fails partway does not reach the teardown that drops the database.
            DropDatabase(database);
            throw;
        }
    }

    private void DropDatabase(string database)
    {
        Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
        Npgsql.NpgsqlConnection.ClearAllPools();
        MySqlConnector.MySqlConnection.ClearAllPools();
        using var admin = Open(ServerDatabase);
        // WITH (FORCE) arrived in PostgreSQL 13; ending the sessions first works on 12 too. DROP DATABASE cannot share a batch.
        if (Platform == Platform.PostgreSQL)
            Run(admin, $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{database}' AND pid <> pg_backend_pid()");
        Run(admin, Platform switch
        {
            Platform.SqlServer => $"IF DB_ID('{database}') IS NOT NULL BEGIN ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}] END",
            Platform.PostgreSQL => $"DROP DATABASE IF EXISTS \"{database}\"",
            _ => $"DROP DATABASE IF EXISTS `{database}`"
        });
    }

    private string Quote(string name) => Platform switch { Platform.SqlServer => $"[{name}]", Platform.PostgreSQL => $"\"{name}\"", _ => $"`{name}`" };

    private IDbConnection Open(string database)
    {
        var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(TestConnection(database));
        connection.Open();
        return connection;
    }

    private static void Run(IDbConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 300;
        cmd.ExecuteNonQuery();
    }

    private string Read(string database, string sql)
    {
        using var db = Open(database);
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar()?.ToString();
    }

    private bool TableExists(string database) => Convert.ToInt64(Read(database, TableCountSql(database, Table))) > 0;

    private void PointThePackageAt(string database) =>
        File.WriteAllText(Path.Join(TemplateDir, "Template.json"),
            $$"""{ "Name": "Main", "DatabaseIdentificationScript": "SELECT '{{database}}'", "ScriptFolders": [ {{Folders}} ] }""");

    private void AssertRefused(DriftRun run, string expected)
    {
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
            Assert.That(run.Log, Has.Some.Contains(expected), "the refusal says why and what to do: " + run.Describe());
            Assert.That(run.Log, Has.None.Contains("Invalid column name").And.None.Contains("Unknown column").And.None.Contains("does not exist"),
                "no raw error from SchemaSmith's own older tables: " + run.Describe());
            Assert.That(run.SummaryJson, Does.Contain(expected), "the summary carries the reason");
            Assert.That(TableExists(_database), Is.False, "no object was changed: the package's table was not created");
            Assert.That(Read(_database, StampSql(_database)), Is.EqualTo(_releasedStamp), "the released helpers are as they were");
        });
    }

    [Test]
    public void ADriftCheckWithoutKindling_RefusesTheReleasedHelpers() =>
        AssertRefused(RunDrift("--Drift", NoKindle), "Drift with KindleTheForge false");

    [Test]
    public void APreviewWithoutKindling_RefusesTheReleasedHelpers() =>
        AssertRefused(RunDrift("", new Dictionary<string, string>(NoKindle) { ["WhatIfONLY"] = "true" }), "KindleTheForge is false, but the SchemaSmith helpers");

    [Test]
    public void ADeployWithoutKindling_RefusesTheReleasedHelpers() =>
        AssertRefused(RunDrift("", NoKindle), "KindleTheForge is false, but the SchemaSmith helpers");

    // A data fix is not checked (Paul, 2026-11-26): it has to run on the helpers the last full release left, as the
    // documented least-privilege account too. Its fix runs once (2.8.0's run-once table); an object script is stamped and
    // its module's grants carried by 2.8.0's ScriptStamp table and CapturePermissions/ReapplyPermissions; and 2.8.0 has
    // no DeploymentHistory table, which a data fix reports at Info, so --ExitNonZeroOnWarning does not fail it.
    [Test]
    public void ADataFix_RunsOnTheReleasedHelpers_AsTheTestAccountAndTheLeastPrivilegeOne()
    {
        var datafix = new Dictionary<string, string>(NoKindle) { ["UpdateTables"] = "false", ["TrackRunOnceMigrations"] = "true" };
        WriteFile("Before", "fix-1.sql", FixScript("fix_1"));
        WriteFile("Views", $"{View}.sql", ViewScript(View, 1));
        try
        {
            var first = RunDrift(WarningsFail, datafix);
            WriteFile("Views", $"{View}.sql", ViewScript(View, 2));
            var again = RunDrift(WarningsFail, datafix);

            // The documented account has no right to create a module, so its data fix carries scripts only.
            File.Delete(Path.Join(TemplateDir, "Views", $"{View}.sql"));
            CreateLeastPrivilegeAccount(_password);
            WriteFile("Before", "fix-2.sql", FixScript("fix_2"));
            var asLeast = new Dictionary<string, string>(datafix) { ["Target:User"] = LeastPrivilegeLogin, ["Target:Password"] = _password };
            var leastFirst = RunDrift(WarningsFail, asLeast);
            var leastAgain = RunDrift(WarningsFail, asLeast);

            Assert.Multiple(() =>
            {
                foreach (var (label, run) in new[] { ("test account", first), ("test account again", again), ("least privilege", leastFirst), ("least privilege again", leastAgain) })
                {
                    Assert.That(run.ExitCode, Is.EqualTo(0), $"{label}, warnings failing the run: {run.Describe()}");
                    Assert.That(run.Log.Where(l => l != null && (l.StartsWith("ERROR") || l.StartsWith("WARN"))), Is.Empty, $"{label}: {run.Describe()}");
                    Assert.That(run.Log, Has.Some.Contains("The deployment record could not be started"), $"{label}: said, at Info: {run.Describe()}");
                }
                Assert.That(Count(FixRowsSql("fix_1")), Is.EqualTo(1), "the fix ran once: the second run found it recorded in 2.8.0's run-once table");
                Assert.That(Count(FixRowsSql("fix_2")), Is.EqualTo(1), "as the least-privilege account too");
                Assert.That(Count(ViewValueSql), Is.EqualTo(2), "the changed view was deployed over the released helpers");
            });
        }
        finally
        {
            foreach (var file in new[] { Path.Join("Before", "fix-1.sql"), Path.Join("Before", "fix-2.sql"), Path.Join("Views", $"{View}.sql") })
                File.Delete(Path.Join(TemplateDir, file));
        }
    }

    // A deploy with kindling on replaces the released helpers with this version's, then deploys; a run without kindling
    // then goes ahead. In a second released database, so the fixture's stays 2.8.0's for the other tests.
    [Test]
    public void ADeployWithKindling_BringsTheReleasedHelpersUpToDate()
    {
        var upgraded = "older28_" + Guid.NewGuid().ToString("N")[..10];
        CreateReleasedDatabase(upgraded);
        try
        {
            PointThePackageAt(upgraded);
            var deploy = RunDrift("", new Dictionary<string, string>());
            var noKindleAfter = RunDrift("", NoKindle);
            Assert.Multiple(() =>
            {
                Assert.That(deploy.ExitCode, Is.EqualTo(0), deploy.Describe());
                Assert.That(TableExists(upgraded), Is.True, deploy.Describe());
                Assert.That(Read(upgraded, StampSql(upgraded)), Is.Not.EqualTo(_releasedStamp), "the helpers were replaced");
                Assert.That(noKindleAfter.ExitCode, Is.EqualTo(0), "a run without kindling now goes ahead: " + noKindleAfter.Describe());
            });
        }
        finally
        {
            PointThePackageAt(_database);
            DropDatabase(upgraded);
        }
    }


    // The data fix's own table, in the product schema, so the documented grants cover it.
    private string FixTable => Platform switch { Platform.SqlServer => "dbo.older_fix", Platform.PostgreSQL => "public.older_fix", _ => $"`{_database}`.older_fix" };
    private string FixScript(string marker) => $"INSERT INTO {FixTable} (marker) VALUES ('{marker}')";
    private string ViewValueSql => Platform switch { Platform.SqlServer => $"SELECT x FROM dbo.{View}", Platform.PostgreSQL => $"SELECT x FROM public.{View}", _ => $"SELECT x FROM `{_database}`.{View}" };
    private string FixRowsSql(string marker) => $"SELECT COUNT(*) FROM {FixTable} WHERE marker = '{marker}'";
}
