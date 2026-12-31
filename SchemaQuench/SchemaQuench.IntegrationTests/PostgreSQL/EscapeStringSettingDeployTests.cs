// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

/// <summary>
/// A database with standard_conforming_strings off, where a backslash in an ordinary string is an escape. Every session the
/// tools open reads it as itself, so the helpers and the package mean what they mean anywhere else.
/// </summary>
[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class EscapeStringSettingDeployTests : ObjectScriptDeployFixture
{
    private readonly string _database = "escapes_" + Guid.NewGuid().ToString("N")[..10];

    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => _database;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "EscapeStringSetting";

    protected override void BeforeConnecting()
    {
        if (Convert.ToInt32(Admin("SELECT current_setting('server_version_num')::int")) >= 190000)
            Assert.Ignore("PostgreSQL 19 no longer turns the setting off.");
        Admin($"CREATE DATABASE {_database}");
        Admin($"ALTER DATABASE {_database} SET standard_conforming_strings = off");
    }

    [OneTimeTearDown]
    public void DropTheDatabase()
    {
        Npgsql.NpgsqlConnection.ClearAllPools();
        Admin($"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{_database}' AND pid <> pg_backend_pid()");
        Admin($"DROP DATABASE IF EXISTS {_database}");
    }

    private object Admin(string sql, string database = "postgres")
    {
        using var admin = new Npgsql.NpgsqlConnection(TestConnection(database));
        admin.Open();
        using var command = admin.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 300;
        return command.ExecuteScalar();
    }

    [Test]
    public void APackageDeploys_KeepsItsBackslashes_AndIsUnchangedTheSecondTime()
    {
        WritePackage("""{ "FolderPath": "Functions", "QuenchSlot": "Objects", "ObjectType": "Functions" }""", "Functions");
        WriteFile("Tables", "public.item.json", """
            { "Schema": "public", "Name": "item", "Columns": [
                { "Name": "id", "DataType": "int4", "Nullable": false }, { "Name": "amount", "DataType": "dec(10,0)", "Nullable": false },
                { "Name": "tags", "DataType": "varchar(20)[3]", "Nullable": true },
                { "Name": "path", "DataType": "varchar(50)", "Nullable": false, "Default": "'C:\\temp'", "Description": "under C:\\temp" } ],
              "Indexes": [ { "Name": "item_pkey", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
            """);
        WriteFile("Functions", "public.folder.sql", "CREATE OR REPLACE FUNCTION public.folder(p text DEFAULT 'C:\\temp') RETURNS text LANGUAGE sql AS 'SELECT $1';");

        Deploy();
        var second = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Admin("SHOW standard_conforming_strings", _database), Is.EqualTo("off"), "set-up");
            Assert.That(Admin("SELECT string_agg(format_type(atttypid, atttypmod), ',' ORDER BY attnum) FROM pg_attribute WHERE attrelid = 'public.item'::regclass AND attnum > 0", _database),
                Is.EqualTo("integer,numeric(10,0),character varying(20)[],character varying(50)"));
            Assert.That(Admin("INSERT INTO public.item (id, amount) VALUES (1, 1) RETURNING path", _database), Is.EqualTo(@"C:\temp"));
            Assert.That(Admin("SELECT col_description('public.item'::regclass, 4)", _database), Is.EqualTo(@"under C:\temp"));
            Assert.That(Admin("SELECT public.folder()", _database), Is.EqualTo(@"C:\temp"));
            Assert.That(second.Audit.Where(r => r.Action != "unchanged"), Is.Empty, second.DescribeAudit());
            Assert.That(second.Outcomes["Functions"], Is.EqualTo(ScriptOutcome.Unchanged));
        });
    }

    // The session's own value must not pass for the database's.
    [Test]
    public void ADeclaredValue_IsComparedWithTheDatabasesOwn()
    {
        WritePackage("");
        string[] DeployDeclaring(string value)
        {
            File.WriteAllText(Path.Join(TemplateDir, "DatabaseSettings.json"),
                $$"""{ "Settings": [ { "Kind": "Parameter", "Name": "standard_conforming_strings", "Value": "{{value}}", "Fix": true, "OnDrift": "Error" } ] }""");
            return Deploy().Audit.Where(r => r.ObjectType == "DatabaseSetting").Select(r => r.Action).ToArray();
        }

        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(DeployDeclaring("off"), Is.Empty, "off is what the database has");
                Assert.That(DeployDeclaring("on"), Is.EqualTo(new[] { "changed" }));
                Npgsql.NpgsqlConnection.ClearAllPools();
                Assert.That(Admin("SHOW standard_conforming_strings", _database), Is.EqualTo("on"));
            });
        }
        finally
        {
            Admin($"ALTER DATABASE {_database} SET standard_conforming_strings = off");
            Npgsql.NpgsqlConnection.ClearAllPools();
        }
    }

    // The driver resets a session it hands out again, back to the database's own setting.
    [Test]
    public void EverySessionReadsABackslashAsItself_ThePooledOnesToo()
    {
        var connectionString = TestConnection(_database) + ";Maximum Pool Size=1;Application Name=escapes";
        var factory = new PostgreSqlConnectionFactory();
        for (var i = 0; i < 3; i++)
        {
            using var connection = factory.GetDbConnection(connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1";
            command.ExecuteScalar();
            command.CommandText = @"SELECT current_setting('standard_conforming_strings') || length('\n')";
            Assert.That(command.ExecuteScalar(), Is.EqualTo("on2"), $"session {i + 1}");
        }
    }
}
