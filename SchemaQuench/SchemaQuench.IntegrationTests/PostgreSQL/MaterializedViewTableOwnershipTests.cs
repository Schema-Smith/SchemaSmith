// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

/// <summary>
/// The materialized view step prunes ownership rows too. A table the product still owns and that still exists keeps its
/// row, whatever the run deployed, so another product stays refused and a later removal still drops the table.
/// </summary>
[Category("PostgreSQL")]
[NonParallelizable]
public class MaterializedViewTableOwnershipTests : ObjectScriptDeployFixture
{
    private const string Owner = "MvTableOwner";
    private const string Intruder = "MvTableIntruder";

    private string _productName = Owner;
    protected override string ProductName => _productName;
    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";

    [SetUp]
    [OneTimeTearDown]
    public void DropObjectsAndOwnership()
    {
        if (Count("SELECT COUNT(*) FROM pg_views WHERE schemaname = 'public' AND viewname = 'mvo_probe'") > 0) Exec("DROP VIEW public.mvo_probe");
        Exec("DROP MATERIALIZED VIEW IF EXISTS public.mvo_view_a; DROP MATERIALIZED VIEW IF EXISTS public.mvo_view_b; DROP TABLE IF EXISTS public.mvo_source, public.mvo_probe; DROP SCHEMA IF EXISTS mvo_other CASCADE");
        if (Count("SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = 'SchemaSmith' AND table_name = 'ProductOwnership'") > 0)
            Exec($"DELETE FROM \"SchemaSmith\".\"ProductOwnership\" WHERE \"ProductName\" IN ('{Owner}', '{Intruder}')");
        _productName = Owner;
    }

    private void WriteOwner(bool probe = true, bool probePreventDrop = false, bool secondView = true)
    {
        _productName = Owner;
        WritePackage("", "Materialized Views");
        WriteFile("Tables", "public.mvo_source.json", """
            { "Schema": "public", "Name": "mvo_source", "Columns": [ { "Name": "id", "DataType": "INTEGER", "Nullable": false } ] }
            """);
        WriteView("mvo_view_a");
        if (secondView) WriteView("mvo_view_b");
        if (probe) WriteFile("Tables", "public.mvo_probe.json", $$"""
            { "Schema": "public", "Name": "mvo_probe", "PreventDrop": {{(probePreventDrop ? "true" : "false")}},
              "Columns": [ { "Name": "id", "DataType": "INTEGER", "Nullable": false }, { "Name": "note", "DataType": "TEXT", "Nullable": true } ] }
            """);
    }

    private void WriteView(string name) => WriteFile("Materialized Views", $"public.{name}.json", $$"""
        { "Schema": "public", "Name": "{{name}}", "Definition": "SELECT id FROM public.mvo_source" }
        """);

    private void DeployOwnerWithARow(bool probePreventDrop = false)
    {
        WriteOwner(probePreventDrop: probePreventDrop);
        Deploy();
        Exec("INSERT INTO public.mvo_probe (id, note) VALUES (1, 'keep me')");
    }

    private string OwnerOf(string name) => Scalar(
        $"SELECT \"ProductName\" FROM \"SchemaSmith\".\"ProductOwnership\" WHERE \"Schema\" = 'public' AND \"TableName\" = '{name}' AND \"IndexName\" IS NULL") as string;

    private bool Exists(string table) => Count($"SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = '{table}'") > 0;

    /// <summary>A second product declaring the table without its data column is refused, and the column and its value stay.</summary>
    private void AssertASecondProductIsRefused()
    {
        _productName = Intruder;
        WritePackage("");
        WriteFile("Tables", "public.mvo_probe.json", """
            { "Schema": "public", "Name": "mvo_probe", "Columns": [ { "Name": "id", "DataType": "INTEGER", "Nullable": false } ] }
            """);
        var second = Deploy(expectSuccess: false);
        Assert.Multiple(() =>
        {
            Assert.That(second.Log, Has.Some.Contains("owned by"), "the second product must be refused: " + string.Join(" | ", second.Log));
            Assert.That(Count("SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'mvo_probe' AND column_name = 'note'"),
                Is.EqualTo(1), "the owner's column is still there");
            Assert.That(Count("SELECT COUNT(*) FROM public.mvo_probe p WHERE to_jsonb(p) ->> 'note' = 'keep me'"), Is.EqualTo(1), "and so is its data");
            Assert.That(OwnerOf("mvo_probe"), Is.EqualTo(Owner));
        });
    }

    [Test]
    public void ARunWithoutTheTables_LeavesThemOwned_SoASecondProductIsStillRefused()
    {
        DeployOwnerWithARow();

        Deploy(updateTables: false);

        Assert.Multiple(() =>
        {
            Assert.That(OwnerOf("mvo_source"), Is.EqualTo(Owner));
            Assert.That(OwnerOf("mvo_probe"), Is.EqualTo(Owner));
        });
        AssertASecondProductIsRefused();
    }

    [Test]
    public void ATableRemovedAfterARunWithoutTheTables_IsStillDropped_AndItsRowGoes()
    {
        DeployOwnerWithARow();
        Deploy(updateTables: false);

        WriteOwner(probe: false);
        Deploy(dropRemovedTables: true);

        Assert.Multiple(() =>
        {
            Assert.That(Exists("mvo_probe"), Is.False, "removed from the package, the table goes");
            Assert.That(OwnerOf("mvo_probe"), Is.Null);
            Assert.That(Exists("mvo_source"), Is.True);
        });
    }

    [Test]
    public void ATableKeptByItsOwnPreventDrop_StaysOwnedAndMarked_WhenItLeavesThePackage()
    {
        DeployOwnerWithARow(probePreventDrop: true);

        WriteOwner(probe: false);
        Deploy(dropRemovedTables: true);
        Deploy(dropRemovedTables: true);

        Assert.That(Scalar("SELECT \"PreventDrop\" FROM \"SchemaSmith\".\"ProductOwnership\" WHERE \"TableName\" = 'mvo_probe' AND \"IndexName\" IS NULL"), Is.EqualTo(true),
            "the marker that keeps the table is on its ownership row");
        Assert.That(Exists("mvo_probe"), Is.True);
        AssertASecondProductIsRefused();
    }

    [Test]
    public void ATableKeptBecauseTableDropsAreOff_StaysOwned_AndIsDroppedOnceTheyAreOn()
    {
        DeployOwnerWithARow();

        WriteOwner(probe: false);
        Deploy(dropRemovedTables: false);
        Assert.That(OwnerOf("mvo_probe"), Is.EqualTo(Owner));

        Deploy(dropRemovedTables: true);
        Assert.That(Exists("mvo_probe"), Is.False, "turning table drops on reaches a table an earlier run kept");
    }

    [Test]
    public void ATableKeptBecauseTableDropsAreOff_IsStillRefusedToASecondProduct()
    {
        DeployOwnerWithARow();

        WriteOwner(probe: false);
        Deploy(dropRemovedTables: false);

        AssertASecondProductIsRefused();
    }

    [TestCase(true)]
    [TestCase(false)]
    public void AMaterializedViewRemovedFromThePackage_LosesItsRow(bool updateTables)
    {
        DeployOwnerWithARow();

        WriteOwner(secondView: false);
        Deploy(updateTables: updateTables);

        Assert.Multiple(() =>
        {
            Assert.That(Count("SELECT COUNT(*) FROM pg_matviews WHERE schemaname = 'public' AND matviewname = 'mvo_view_b'"), Is.Zero);
            Assert.That(OwnerOf("mvo_view_b"), Is.Null, "the removed view's row goes");
            Assert.That(OwnerOf("mvo_view_a"), Is.EqualTo(Owner), "the declared view's row stays");
        });
    }

    [Test]
    public void ATableDroppedByHand_LosesItsRow_OnARunWithoutTheTables()
    {
        DeployOwnerWithARow();
        Exec("DROP TABLE public.mvo_probe; CREATE SCHEMA mvo_other; CREATE TABLE mvo_other.mvo_probe (id INTEGER)");

        Deploy(updateTables: false);

        Assert.That(OwnerOf("mvo_probe"), Is.Null, "a row for a table that no longer exists would refuse the name to another product, and one of that name in another schema is not it");
    }

    [Test]
    public void ATableReplacedByAViewOfItsName_LosesItsRow_OnARunWithoutTheTables()
    {
        DeployOwnerWithARow();
        Exec("DROP TABLE public.mvo_probe; CREATE VIEW public.mvo_probe AS SELECT 1 AS id");

        Deploy(updateTables: false);

        Assert.That(OwnerOf("mvo_probe"), Is.Null, "the view is not the product's table");
    }

    // Through the whole product, because the environment's PreventDrop is applied there.
    [Test]
    public void ATableKeptByTheEnvironmentsPreventDrop_StaysOwned_AndIsStillRefusedToASecondProduct()
    {
        DeployOwnerWithARow();

        WriteOwner(probe: false);
        var kept = RunDrift("", new Dictionary<string, string> { ["PreventDrop"] = "true" });

        Assert.That(kept.ExitCode, Is.Zero, kept.Describe());
        Assert.That(Exists("mvo_probe"), Is.True, "precondition: the environment keeps the table");
        AssertASecondProductIsRefused();
    }

    [Test]
    public void APartitionedTable_IsATableToo_AndKeepsItsRow()
    {
        DeployOwnerWithARow();
        Exec("DROP TABLE public.mvo_probe; CREATE TABLE public.mvo_probe (id INTEGER NOT NULL, note TEXT) PARTITION BY RANGE (id)");

        Deploy(updateTables: false);

        Assert.That(OwnerOf("mvo_probe"), Is.EqualTo(Owner));
    }
}
