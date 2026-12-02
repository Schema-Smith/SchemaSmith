// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

/// <summary>
/// A database whose collation upper-cases i to a dotted I (ICU tr-TR, PostgreSQL 15+). The deploy upper-cases a declared
/// foreign-key action, and under the database's own rules "no action" became "NO ACTİON", a syntax error.
/// </summary>
[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class TurkishCollationDeployTests : ObjectScriptDeployFixture
{
    private readonly string _database = "turkish_" + Guid.NewGuid().ToString("N")[..10];

    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => _database;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "TurkishCollation";

    protected override void BeforeConnecting()
    {
        if (Convert.ToInt32(Admin("SELECT current_setting('server_version_num')::int")) < 150000)
            Assert.Ignore("An ICU locale for one database needs PostgreSQL 15.");
        Admin($"CREATE DATABASE {_database} TEMPLATE template0 LOCALE_PROVIDER icu ICU_LOCALE 'tr-TR' LOCALE 'C.UTF-8'");
    }

    [OneTimeTearDown]
    public void DropTheDatabase()
    {
        Npgsql.NpgsqlConnection.ClearAllPools();
        Admin($"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{_database}' AND pid <> pg_backend_pid()");
        Admin($"DROP DATABASE IF EXISTS {_database}");
    }

    private object Admin(string sql)
    {
        using var admin = new Npgsql.NpgsqlConnection(TestConnection("postgres"));
        admin.Open();
        using var command = admin.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 300;
        return command.ExecuteScalar();
    }

    [Test]
    public void ALowerCaseAction_DeploysAndIsStoredAsTheAction()
    {
        WritePackage("");
        WriteFile("Tables", "public.tk_parent.json", """
            { "Schema": "public", "Name": "tk_parent", "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false } ],
              "Indexes": [ { "Name": "pk_tk_parent", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
            """);
        WriteFile("Tables", "public.tk_child.json", """
            { "Schema": "public", "Name": "tk_child", "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "parent_id", "DataType": "integer", "Nullable": true } ],
              "Indexes": [ { "Name": "pk_tk_child", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "ForeignKeys": [ { "Name": "tk_child_parent", "Columns": "parent_id", "RelatedTableSchema": "public", "RelatedTable": "tk_parent", "RelatedColumns": "id", "DeleteAction": "cascade", "UpdateAction": "no action" } ] }
            """);

        Deploy();
        Deploy();

        Assert.That(Scalar("SELECT confdeltype::text || confupdtype::text FROM pg_constraint WHERE conname = 'tk_child_parent'"), Is.EqualTo("ca"),
            "ON DELETE CASCADE, ON UPDATE NO ACTION");
    }

    // An exclusion constraint has no online form, so a table whose OnlineApply is Require refuses it. Read as "REQUİRE",
    // the mode matched nothing and the constraint was built with the plain statement.
    [Test]
    public void ALowerCaseOnlineApplyRequire_RefusesWhatCannotBeBuiltOnline()
    {
        WritePackage("");
        WriteFile("Tables", "public.tk_online.json", """
            { "Schema": "public", "Name": "tk_online", "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "c", "DataType": "integer", "Nullable": true } ],
              "Indexes": [ { "Name": "pk_tk_online", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
            """);
        Deploy();
        WriteFile("Tables", "public.tk_online.json", """
            { "Schema": "public", "Name": "tk_online", "OnlineApply": "require",
              "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "c", "DataType": "integer", "Nullable": true } ],
              "Indexes": [ { "Name": "pk_tk_online", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "ExcludeConstraints": [ { "Name": "ex_tk_online_c", "AccessMethod": "btree", "ExcludeColumns": [ { "Column": "c", "Operator": "=" } ] } ] }
            """);

        var result = Deploy(expectSuccess: false);

        Assert.That(result.Failure, Is.Not.Null, "the deploy refused nothing: OnlineApply \"require\" was not read as Require");
        Assert.Multiple(() =>
        {
            Assert.That(result.Failure.Error, Does.Contain("OnlineApply is Require"), "the deploy refuses the exclusion constraint");
            Assert.That(Scalar("SELECT count(*) FROM pg_constraint WHERE conname = 'ex_tk_online_c'"), Is.EqualTo(0L), "and builds nothing");
        });
    }
}
