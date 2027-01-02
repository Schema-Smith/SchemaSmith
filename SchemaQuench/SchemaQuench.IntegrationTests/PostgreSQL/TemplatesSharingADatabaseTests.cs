// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
public class TemplatesSharingADatabaseTests : SchemaTemplateSharingADatabaseSharedTests
{
    protected override string OwnSchema => "public";
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string ProductPlatform => "PostgreSQL";
    protected override string AdminDatabase => "postgres";
    protected override string DatabaseColumn => "table_catalog";
    protected override string IdentificationScript => "SELECT datname FROM pg_database WHERE datname = '{{ShareDB}}'";
    protected override string CurrentDatabaseScript => "SELECT current_database()";
    protected override string TableFileName(string table) => $"public.{table}.json";
    protected override string TableJson(string table) => $$"""
        { "Schema": "public", "Name": "{{table}}",
          "Columns": [ { "Name": "id", "DataType": "INTEGER", "Nullable": false }, { "Name": "code", "DataType": "TEXT", "Nullable": true } ],
          "Indexes": [ { "Name": "pk_{{table}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" },
                       { "Name": "ix_{{table}}_code", "IndexColumns": "code" } ] }
        """;
    protected override string Qualified(string table) => $"public.{table}";

    // PostgreSQL records the template that owns a table; a moved table's rows follow it, so that template's own
    // PreventDrop refresh and prunes see them.
    [Test]
    public void AMovedTablesOwnershipRows_NameTheTemplateThatNowDeclaresIt()
    {
        Deploy("v1", ("Main", ["p_a", "p_b"]));

        Deploy("v2", ("Main", ["p_a"]), ("Tenant", ["p_b"]));

        Assert.That(Scalar(Db, """
            SELECT string_agg(DISTINCT template_name, ',') FROM "SchemaSmith"."ProductOwnership"
             WHERE "TableName" = 'p_b'
            """), Is.EqualTo("Tenant"), "the table's row and its index rows");
    }

    // P_A in another template is another table, and was taken for the one that stays behind.
    [Test]
    public void ThePackagesLastTableRemoved_IsNamed_BesideATableApartOnlyInCase()
    {
        Deploy("v1", ("Main", ["p_a"]));

        Deploy("v2", ("Main", []), ("Tenant", ["P_A"]));

        Assert.That(WarningsNaming("declares no table"), Has.Count.EqualTo(1).And.All.Contain("public.p_a"));
    }

    // PostgreSQL stores the first 63 bytes, and the ownership row holds the stored name.
    [Test]
    public void AnotherTemplatesTableWithALongName_KeepsItsRows()
    {
        var name = "p_" + new string('x', 60) + "_the_end";
        var stored = name[..63];
        Deploy("v1", ("Main", [name]), ("Tenant", ["p_b"]));
        AddRow(stored);

        Deploy("v2", ["Tenant"], ("Main", [name]), ("Tenant", ["p_b"]));

        Assert.That(TableExists(stored) ? Rows(stored) : -1, Is.EqualTo(1));
    }

    [Test]
    public void ATemplateWithoutTables_SaysNothingOfAnotherTemplatesTableWithALongName()
    {
        var name = "p_" + new string('x', 60) + "_the_end";
        Deploy("v1", ("Main", [name]), ("Tenant", ["p_b"]));

        Deploy("v2", ("Main", [name]), ("Tenant", []));

        Assert.That(WarningsNaming("declares no table"), Is.Empty);
    }

    // Main declares no table in that schema, so its drop pass never looks there.
    [Test]
    public void ATemplateThatMayMatchNoDatabase_IsNotWarnedOf_ForATableOutOfTheOthersReach()
    {
        Exec(Db, "CREATE SCHEMA apart");
        _inSchemaApart = "Tenant";
        Deploy("v1", ("Main", ["p_a"]), ("Tenant", ["p_b"]));
        MayMatchNothing("Tenant");

        Deploy("v2", ("Main", ["p_a"]), ("Tenant", ["p_b"]));

        Assert.That(TableExists("p_z"), Is.True);
        Assert.That(WarningsNaming("matched no database"), Has.Count.EqualTo(1).And.All.Contains("public.p_b").And.All.Not.Contains("p_z"));
    }

    private string _inSchemaApart = "";
    private readonly System.Collections.Generic.Dictionary<string, string[]> _views = [];
    private (string, string)[] _settings = [];
    protected override (string Name, string Value)[] Settings => _settings;

    [SetUp]
    public void NoViews()
    {
        _views.Clear();
        _settings = [];
        _inSchemaApart = "";
    }

    protected override void WriteMore(string template, string templateFolder)
    {
        base.WriteMore(template, templateFolder);
        if (template == _inSchemaApart)
            System.IO.File.WriteAllText(System.IO.Path.Join(templateFolder, "Tables", "apart.p_z.json"), TableJson("p_z").Replace("\"public\"", "\"apart\""));
        if (!_views.TryGetValue(template, out var views)) return;
        var folder = System.IO.Path.Join(templateFolder, "Materialized Views");
        System.IO.Directory.CreateDirectory(folder);
        foreach (var view in views)
            System.IO.File.WriteAllText(System.IO.Path.Join(folder, $"public.{view}.json"),
                $$"""{ "Schema": "public", "Name": "{{view}}", "Definition": "SELECT id, code FROM public.p_a", "Indexes": [ { "Name": "ix_{{view}}", "Unique": true, "IndexColumns": "id" } ] }""");
    }

    // Oids, so a view or index dropped and built again under the same name counts as another one.
    private string ViewsAndIndexes() => Scalar(Db, """
        SELECT string_agg(relname || ':' || oid, ',' ORDER BY relname) FROM pg_class
         WHERE relname IN ('mv_a', 'mv_b', 'ix_mv_a', 'ix_mv_b')
        """)?.ToString() ?? "";

    private string ViewOwners() => Scalar(Db, """
        SELECT string_agg("TableName" || '=' || template_name, ',' ORDER BY "TableName") FROM "SchemaSmith"."ProductOwnership"
         WHERE "TableName" LIKE 'mv%' AND "IndexName" IS NULL
        """)?.ToString() ?? "";

    // The ownership row was looked for by view and template, and its unique key has no template: every deploy after the move
    // failed on the key. The template that runs first dropped the view when it still declared another.
    [TestCase("Main", "Tenant", null)]
    [TestCase("Tenant", "Main", null)]
    [TestCase("Main", "Tenant", "DropViewsRemovedFromProduct")]
    public void AMaterializedViewMovedToAnotherTemplate_StaysInPlace_AndItsOwnershipFollows(string from, string to, string dropsOff)
    {
        _settings = dropsOff == null ? [] : [(dropsOff, "false")];
        _views[from] = ["mv_a", "mv_b"];
        Deploy("v1", ("Main", ["p_a"]), ("Tenant", ["p_b"]));
        var before = ViewsAndIndexes();
        Assert.That(before, Does.Contain("ix_mv_a").And.Contain("ix_mv_b"), "setup");

        _views[from] = ["mv_a"];
        _views[to] = ["mv_b"];
        _settings = [.. _settings, ("WhatIfONLY", "true")];
        Deploy("v2", ("Main", ["p_a"]), ("Tenant", ["p_b"]));
        Assert.That(ProgressNaming("Dropping materialized view"), Is.Empty, "the preview");
        _settings = _settings[..^1];

        foreach (var deploy in new[] { "the move", "the next deploy" })
        {
            Deploy("v2", ("Main", ["p_a"]), ("Tenant", ["p_b"]));
            Assert.Multiple(() =>
            {
                Assert.That(ViewsAndIndexes(), Is.EqualTo(before), $"{deploy}: neither view nor index was built again");
                Assert.That(ViewOwners(), Is.EqualTo($"mv_a={from},mv_b={to}"), deploy);
            });
        }
    }

    [Test]
    public void AMaterializedViewOfARenamedTemplate_StaysInPlace_AndItsOwnershipFollows()
    {
        _views["Main"] = ["mv_a"];
        Deploy("v1", ("Main", ["p_a"]));
        var before = ViewsAndIndexes();

        _views.Clear();
        _views["Renamed"] = ["mv_a"];
        Deploy("v2", ("Renamed", ["p_a"]));

        Assert.Multiple(() =>
        {
            Assert.That(ViewsAndIndexes(), Is.EqualTo(before));
            Assert.That(ViewOwners(), Is.EqualTo("mv_a=Renamed"));
        });
    }

    protected override string CreateDatabaseSql(string db) => $"CREATE DATABASE {db}";
    // WITH (FORCE) is PostgreSQL 13+; the floor is 12.
    protected override string DropDatabaseSql(string db) =>
        $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{db}' AND pid <> pg_backend_pid();\nDROP DATABASE IF EXISTS {db}";
}
