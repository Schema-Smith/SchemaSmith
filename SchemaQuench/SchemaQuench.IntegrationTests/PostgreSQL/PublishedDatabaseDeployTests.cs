// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

/// <summary>
/// A database with a FOR ALL TABLES publication that publishes updates and deletes. SchemaSmith's own tables fall under it,
/// and PostgreSQL refuses an UPDATE or DELETE on a published table that has neither a primary key nor a replica identity,
/// so every run stopped while it set up its helpers. Each test has a database of its own.
/// </summary>
[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class PublishedDatabaseDeployTests : ObjectScriptDeployFixture
{
    private const string PublishEverything = "CREATE PUBLICATION everything FOR ALL TABLES";
    private const string WithoutAnIdentity = """
        SELECT COALESCE(string_agg(c.relname::text, ', ' ORDER BY c.relname), '')
          FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
         WHERE n.nspname = 'SchemaSmith' AND c.relkind = 'r' AND c.relreplident = 'd'
           AND NOT EXISTS (SELECT 1 FROM pg_index i WHERE i.indrelid = c.oid AND i.indisprimary)
        """;
    private static readonly Dictionary<string, string> DropRemoved = new() { ["DropTablesRemovedFromProduct"] = "true" };

    private readonly string _role = "ss_pub_" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _password = "Pb!" + Guid.NewGuid().ToString("N")[..20];
    private string _database = "postgres";

    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => _database;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "PublishedDatabase";

    [SetUp]
    public void CreateTheDatabaseAndPackage()
    {
        var database = "published_" + Guid.NewGuid().ToString("N")[..10];
        Exec($"CREATE DATABASE \"{database}\"");
        _database = database;
        Connection.ChangeDatabase(database);
        WritePackage("""{ "FolderPath": "Views", "QuenchSlot": "Objects", "ObjectType": "Views" }""", "Views");
        WriteTable("kept", "id");
        WriteTable("removed", "id");
        WriteView(1);
    }

    [TearDown]
    public void DropTheDatabase()
    {
        Connection.ChangeDatabase("postgres");
        Npgsql.NpgsqlConnection.ClearAllPools();
        // WITH (FORCE) arrived in PostgreSQL 13; ending the sessions first works on 12, the floor, too.
        Exec($"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{_database}' AND pid <> pg_backend_pid()");
        Exec($"DROP DATABASE IF EXISTS \"{_database}\"");
        Exec($"DROP ROLE IF EXISTS {_role}");
        _database = "postgres";
    }

    private void WriteTable(string name, params string[] columns) => WriteFile("Tables", $"public.{name}.json", $$"""
        { "Schema": "public", "Name": "{{name}}",
          "Columns": [ {{string.Join(", ", Array.ConvertAll(columns, c => $"{{ \"Name\": \"{c}\", \"DataType\": \"integer\", \"Nullable\": {(c == "id" ? "false" : "true")} }}"))}} ],
          "Indexes": [ { "Name": "pk_{{name}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
        """);

    private void WriteView(int value) => WriteFile("Views", "public.v.sql", $"CREATE OR REPLACE VIEW public.v AS SELECT {value} AS x");

    // A column, a changed script and a removed table: the last two delete from ScriptStamp and ProductOwnership.
    private void DeployAChange(string when)
    {
        WriteTable("kept", "id", "size");
        File.Delete(Path.Join(TemplateDir, "Tables", "public.removed.json"));
        WriteView(2);

        var run = RunDrift("", DropRemoved);

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.Zero, $"{when}: {run.Describe()}");
            Assert.That(run.Log, Has.None.Contains("replica identity"), when);
            Assert.That(Count("SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'kept' AND column_name = 'size'"), Is.EqualTo(1), $"{when}: the column was added");
            Assert.That(Count("SELECT COUNT(*) FROM pg_class WHERE relname = 'removed' AND relkind = 'r'"), Is.Zero, $"{when}: the removed table was dropped");
            Assert.That(Count("SELECT CASE WHEN to_regclass('public.v') IS NULL THEN 0 ELSE 1 END"), Is.EqualTo(1), $"{when}: the view is there");
            Assert.That(Count("SELECT COUNT(*) FROM \"SchemaSmith\".\"ScriptStamp\""), Is.EqualTo(1), $"{when}: the script's stamp was replaced");
            Assert.That(Count("SELECT COUNT(*) FROM \"SchemaSmith\".\"ProductOwnership\" WHERE \"TableName\" = 'removed' AND \"IndexName\" IS NULL"), Is.Zero, $"{when}: the table's ownership row went with it");
            Assert.That(Scalar(WithoutAnIdentity), Is.EqualTo(""), $"{when}: no SchemaSmith table is left that a publication would close to updates and deletes");
        });
    }

    private void DeployFirst()
    {
        var run = RunDrift("", DropRemoved);
        Assert.That(run.ExitCode, Is.Zero, run.Describe());
    }

    // What an earlier release left: another stamp, and the default identity on every one of its tables.
    private void MakeTheHelpersAnEarlierReleases()
    {
        foreach (var table in new[] { "KindleStamp", "ScriptStamp", "ProductOwnership" })
            Exec($"ALTER TABLE \"SchemaSmith\".\"{table}\" REPLICA IDENTITY DEFAULT");
        Exec("UPDATE \"SchemaSmith\".\"KindleStamp\" SET \"Stamp\" = 'an-earlier-release'");
    }

    [Test]
    public void ANewDatabase_WithThePublication_TakesAFirstDeployAndAChange()
    {
        Exec(PublishEverything);

        DeployFirst();

        DeployAChange("after a first deploy");
    }

    [Test]
    public void ADatabaseAnEarlierReleaseDeployedTo_BeforeThePublication_TakesAChange()
    {
        DeployFirst();
        MakeTheHelpersAnEarlierReleases();
        Exec(PublishEverything);

        DeployAChange("over an earlier release's helpers");
    }

    // The helpers are current, so this run installs nothing: what it needs was set before there was a publication.
    [Test]
    public void AnUpToDateDatabase_TakesAChange_OnceThePublicationIsAdded()
    {
        DeployFirst();
        Exec(PublishEverything);

        DeployAChange("over current helpers");
    }

    [Test]
    public void ADriftCheck_OverAnEarlierReleasesHelpers_Answers_AndLeavesTheTablesAsTheyWere()
    {
        DeployFirst();
        MakeTheHelpersAnEarlierReleases();
        Exec(PublishEverything);

        var run = RunDrift();

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.Zero, run.Describe());
            Assert.That(Scalar(WithoutAnIdentity), Is.EqualTo("KindleStamp, ProductOwnership, ScriptStamp"), "a drift check changes nothing");
            Assert.That(Scalar("SELECT \"Stamp\" FROM \"SchemaSmith\".\"KindleStamp\""), Is.EqualTo("an-earlier-release"));
        });
    }

    // Only a table's owner may set its replica identity. A role that owns the rest of the helpers and may write the stamp
    // could bring them up to date, and still can.
    [Test]
    public void ARoleThatDoesNotOwnTheStampTable_StillUpdatesTheHelpers()
    {
        Exec($"CREATE ROLE {_role} LOGIN PASSWORD '{_password}'");
        Exec($"GRANT CREATE ON DATABASE \"{_database}\" TO {_role}");
        KindleAsTheRole();
        MakeTheHelpersAnEarlierReleases();
        Exec($"ALTER TABLE \"SchemaSmith\".\"KindleStamp\" OWNER TO CURRENT_USER; GRANT SELECT, INSERT, DELETE ON \"SchemaSmith\".\"KindleStamp\" TO {_role}");

        Assert.DoesNotThrow(KindleAsTheRole);

        Assert.Multiple(() =>
        {
            Assert.That(Scalar("SELECT \"Stamp\" FROM \"SchemaSmith\".\"KindleStamp\""), Is.EqualTo(ForgeKindler.ComputeKindleStamp(Platform.PostgreSQL)), "the helpers were brought up to date");
            Assert.That(Scalar(WithoutAnIdentity), Is.EqualTo("KindleStamp"), "the two tables the role owns are set, the other is left to its owner");
        });
    }

    private void KindleAsTheRole()
    {
        var connectionString = new Npgsql.NpgsqlConnectionStringBuilder(TestConnection(_database)) { Username = _role, Password = _password }.ConnectionString;
        using var connection = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        ForgeKindler.KindleTheForge(command, Platform.PostgreSQL);
    }
}
