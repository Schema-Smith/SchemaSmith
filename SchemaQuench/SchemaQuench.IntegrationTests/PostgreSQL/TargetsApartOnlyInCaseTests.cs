// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
public class TargetsApartOnlyInCaseTests : TargetsApartOnlyInCaseSharedTests
{
    private readonly string _lower = "apart_case_" + Guid.NewGuid().ToString("N")[..10];
    private string Upper => "Apart_Case_" + _lower[11..];

    protected override Platform Platform => Platform.PostgreSQL;
    protected override string AdminDatabase => "postgres";
    protected override string ProductName => "ApartInCasePg";

    [OneTimeSetUp]
    public void CreateTheDatabases()
    {
        foreach (var name in new[] { _lower, Upper }) Exec(AdminDatabase, $"CREATE DATABASE \"{name}\"");
    }

    [OneTimeTearDown]
    public void DropTheDatabases()
    {
        foreach (var name in new[] { _lower, Upper })
        {
            Exec(AdminDatabase, $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{name}' AND pid <> pg_backend_pid()");
            Exec(AdminDatabase, $"DROP DATABASE IF EXISTS \"{name}\"");
        }
    }

    // #975: the value was read from one database and used for both, and the two wrote one checkpoint file at once.
    [Test]
    public void TwoDatabases_EachGetTheirOwnQueryTokenValue()
    {
        WritePackage($$"""
            { "Name": "Main", "DatabaseIdentificationScript": "SELECT datname FROM pg_database WHERE lower(datname) = '{{_lower}}' ORDER BY 1",
              "ScriptTokens": { "Here": "<*Query*>SELECT current_database()" },
              "ScriptFolders": [ { "FolderPath": "Scripts", "QuenchSlot": "Before" } ] }
            """, ("Scripts/a.sql", "CREATE TABLE IF NOT EXISTS public.here (name TEXT); DELETE FROM public.here; INSERT INTO public.here VALUES ('{{Here}}');"));

        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Scalar(_lower, "SELECT name FROM public.here"), Is.EqualTo(_lower));
            Assert.That(Scalar(Upper, "SELECT name FROM public.here"), Is.EqualTo(Upper));
        });
    }

    // #975: a table another template declares for the one database counted as declared for the other too, so it was never
    // dropped there. The drop is like that of any removed table: DestructiveChangePolicy decides, and a preview lists it.
    [Test]
    public void ATableRemovedFromOneDatabasesTemplate_IsDroppedThere_AsDestructiveChangePolicySays()
    {
        const string table = """
            { "Name": "twin_kept", "Schema": "public", "Columns": [ { "Name": "id", "DataType": "INTEGER", "Nullable": false } ],
              "Indexes": [ { "Name": "pk_twin_kept", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
            """;
        void WriteBoth(bool upperHasTheTable)
        {
            RemoveThePackage();
            WritePackage($$"""{ "Name": "Main", "DatabaseIdentificationScript": "SELECT '{{Upper}}'", "ScriptFolders": [] }""", ("Tables/other.json", table.Replace("twin_kept", "twin_other")));
            if (upperHasTheTable) Write("Templates/Main/Tables/kept.json", table);
            Write("Product.json", $$"""{ "Name": "{{ProductName}}", "Platform": "PostgreSQL", "ValidationScript": "SELECT 1", "TemplateOrder": ["Main", "Second"], "ScriptFolders": [] }""");
            Write("Templates/Second/Template.json", $$"""{ "Name": "Second", "DatabaseIdentificationScript": "SELECT '{{_lower}}'", "ScriptFolders": [] }""");
            Write("Templates/Second/Tables/kept.json", table);
        }
        long Tables(string database) => (long)Scalar(database, "SELECT COUNT(*) FROM pg_tables WHERE tablename = 'twin_kept'");
        static (string, string) Policy(string value) => ("Target:DestructiveChangePolicy", value);
        WriteBoth(upperHasTheTable: true);
        Deploy();
        Exec(Upper, "INSERT INTO public.twin_kept VALUES (1)");
        WriteBoth(upperHasTheTable: false);

        var preview = Run("--WhatIf", Policy("warn"));
        Assert.Multiple(() =>
        {
            Assert.That(preview.Log, Has.Some.Matches<string>(l => l.Contains("twin_kept") && l.Contains("drop", StringComparison.OrdinalIgnoreCase)), "the preview lists it: " + string.Join("\n", preview.Log));
            Assert.That(Tables(Upper), Is.EqualTo(1));
        });

        var refused = Run("", Policy("fail"));
        Assert.Multiple(() =>
        {
            Assert.That(refused.Exit, Is.EqualTo(2));
            Assert.That(refused.Log, Has.Some.Matches<string>(l => l.StartsWith("Error ", StringComparison.Ordinal) && l.Contains("Destructive change refused") && l.Contains("public.twin_kept")), string.Join("\n", refused.Log));
            Assert.That(Tables(Upper), Is.EqualTo(1), "refused, so it stays");
        });

        var warned = Run("", Policy("warn"));
        Assert.Multiple(() =>
        {
            Assert.That(warned.Log, Has.Some.Matches<string>(l => l.StartsWith("Warn ", StringComparison.Ordinal) && l.Contains("table public.twin_kept dropped")), string.Join("\n", warned.Log));
            Assert.That(Tables(Upper), Is.Zero, "removed from the template of this database");
            Assert.That(Tables(_lower), Is.EqualTo(1), "still declared for the other");
        });
    }

    // #977
    [Test]
    public void TwoTenantSchemas_EachGetTheirTable()
    {
        Exec(_lower, "CREATE SCHEMA IF NOT EXISTS \"Sales\"; CREATE SCHEMA IF NOT EXISTS sales");
        WritePackage($$"""
            { "Name": "Main", "DatabaseIdentificationScript": "SELECT '{{_lower}}'",
              "SchemaIdentificationScript": "SELECT nspname FROM pg_namespace WHERE lower(nspname) = 'sales' ORDER BY 1", "ScriptFolders": [] }
            """, ("Tables/orders.json", """
            { "Name": "orders", "Columns": [ { "Name": "id", "DataType": "INTEGER", "Nullable": false } ],
              "Indexes": [ { "Name": "pk_orders", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
            """));

        Deploy();
        Deploy();

        Assert.That(Scalar(_lower, "SELECT string_agg(table_schema, ',' ORDER BY table_schema COLLATE \"C\") FROM information_schema.tables WHERE table_name = 'orders'"),
            Is.EqualTo("Sales,sales"));
    }
}
