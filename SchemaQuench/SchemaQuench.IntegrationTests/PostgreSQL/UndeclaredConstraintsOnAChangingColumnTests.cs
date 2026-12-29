// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using Npgsql;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

/// <summary>
/// PostgreSQL carries a check, a foreign key and an exclusion constraint through a change of the column's type. The deploy
/// takes declared ones off first and puts them back; one the package does not declare is left to the engine when its drop
/// setting is off, and dropped when it is on.
/// </summary>
[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class UndeclaredConstraintsOnAChangingColumnTests : ObjectScriptDeployFixture
{
    private const string Table = "uco_orders", Parent = "uco_customers";
    private const string KeepAll = "\"DropCheckConstraintsRemovedFromProduct\": false, \"DropExcludeConstraintsRemovedFromProduct\": false, \"DropForeignKeysRemovedFromProduct\": false,";
    private const string All = "ck_uco_dba c, ex_uco_dba x, fk_uco_dba f";

    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "UndeclaredConstraintsOnAChangingColumnProduct";

    [SetUp]
    [TearDown]
    public void DropThem() => Exec($"DROP TABLE IF EXISTS public.{Table}; DROP TABLE IF EXISTS public.{Parent}");

    private void WriteTables(string type, string settings)
    {
        WriteFile("Tables", Parent + ".json", $$"""
            { "Name": "{{Parent}}", "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "{{Parent}}_pkey", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
            """);
        WriteFile("Tables", Table + ".json", $$"""
            { "Name": "{{Table}}", {{settings}}
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false },
                           { "Name": "qty", "DataType": "{{type}}", "Nullable": false },
                           { "Name": "customer_id", "DataType": "{{type}}", "Nullable": false } ],
              "Indexes": [ { "Name": "{{Table}}_pkey", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
            """);
    }

    private void DeployedWithUndeclaredConstraints(string settings)
    {
        WritePackage("");
        WriteTables("INT", settings);
        Deploy();
        Exec($"INSERT INTO public.{Parent} VALUES (1)");
        Exec($"INSERT INTO public.{Table} (id, qty, customer_id) VALUES (1, 5, 1)");
        Exec($"ALTER TABLE public.{Table} ADD CONSTRAINT ck_uco_dba CHECK (qty > 0), "
             + $"ADD CONSTRAINT fk_uco_dba FOREIGN KEY (customer_id) REFERENCES public.{Parent} (id), ADD CONSTRAINT ex_uco_dba EXCLUDE USING btree (qty WITH =)");
    }

    private string Constraints() => Scalar(
        $"SELECT COALESCE(string_agg(conname || ' ' || contype::text, ', ' ORDER BY conname), '') FROM pg_constraint WHERE conrelid = 'public.{Table}'::regclass AND conname LIKE '%uco_dba'").ToString();

    private string ColumnTypes() => Scalar(
        $"SELECT string_agg(format_type(atttypid, atttypmod), ',' ORDER BY attnum) FROM pg_attribute WHERE attrelid = 'public.{Table}'::regclass AND attnum > 1 AND NOT attisdropped").ToString();

    private bool Refused(string values)
    {
        try { Exec($"INSERT INTO public.{Table} (id, qty, customer_id) VALUES ({values})"); return false; }
        catch (PostgresException) { return true; }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void WithDropsOff_ATypeChange_KeepsThem(bool preventDrop)
    {
        var settings = preventDrop ? "" : KeepAll;
        DeployedWithUndeclaredConstraints(settings);
        WriteTables("BIGINT", settings);

        var run = Deploy(preventDrop: preventDrop);

        Assert.Multiple(() =>
        {
            Assert.That(ColumnTypes(), Is.EqualTo("bigint,bigint"), "the columns are changed");
            Assert.That(Constraints(), Is.EqualTo(All));
            Assert.That(Refused("2, -1, 1"), Is.True, "a row the check forbids");
            Assert.That(Refused("3, 6, 99"), Is.True, "a row the key forbids");
            Assert.That(Refused("4, 5, 1"), Is.True, "a row the exclusion forbids");
            if (preventDrop)
                foreach (var name in new[] { "ck_uco_dba", "fk_uco_dba", "ex_uco_dba" })
                    Assert.That(run.Audit.Count(r => r.Action == "dropSuppressed" && r.ObjectName.EndsWith("." + name)), Is.EqualTo(1), name + ": " + run.DescribeAudit());
        });
    }

    [Test]
    public void WithDropsOn_ATypeChange_DropsThem()
    {
        DeployedWithUndeclaredConstraints("");
        WriteTables("BIGINT", "");

        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(ColumnTypes(), Is.EqualTo("bigint,bigint"));
            Assert.That(Constraints(), Is.Empty);
        });
    }
}
