// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Isolators;
using Schema.Utility;
using Microsoft.Extensions.Configuration;
using Npgsql;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

[Category("PostgreSQL")]
[TestFixture]
[NonParallelizable]
public class MaterializedViewQuenchTests
{
    private readonly string _productName = "MvQuenchTests";
    private readonly string _adminConnectionString;

    public MaterializedViewQuenchTests()
    {
        var config = FactoryContainer.Resolve<IConfigurationRoot>();
        var connProps = ConnectionString.ReadProperties(config, "Target:ConnectionProperties");
        _adminConnectionString = ConnectionString.Build(Platform.PostgreSQL, config["Target:Server"], "postgres", config["Target:User"], config["Target:Password"], config["Target:Port"], connProps);
        _mvTestDb = config["ScriptTokens:MainDB"];
    }

    // The suite's kindled database, not one of this fixture's own: nothing here is a database-level setting, and a database
    // of its own cost a CREATE DATABASE and a kindle every run. Isolation is by name (mvq_test_source, mv_test, mv_audit),
    // and the objects and this product's ownership rows are removed at both ends.
    private readonly string _mvTestDb;

    [OneTimeSetUp]
    public void Setup()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();
        DropOwnObjects(cmd);

        // Create the source table for our materialized view tests
        cmd.CommandText = @"
CREATE TABLE public.mvq_test_source (id INT, name VARCHAR(100), amount DECIMAL(10,2));
INSERT INTO public.mvq_test_source VALUES (1, 'Alice', 100.00), (2, 'Bob', 200.00);
";
        cmd.ExecuteNonQuery();
    }

    [OneTimeTearDown]
    public void TearDown()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();
        DropOwnObjects(cmd);
    }

    private void DropOwnObjects(IDbCommand cmd)
    {
        cmd.CommandText = $@"
DROP MATERIALIZED VIEW IF EXISTS public.mv_test CASCADE;
DROP MATERIALIZED VIEW IF EXISTS public.mv_audit CASCADE;
DROP TABLE IF EXISTS public.mvq_test_source CASCADE;
DELETE FROM ""SchemaSmith"".""ProductOwnership"" WHERE ""ProductName"" IN ('{_productName}', 'WrongProduct') AND ""TableName"" IN ('mv_test', 'mv_audit');";
        cmd.ExecuteNonQuery();
    }

    [Test]
    public void InitialQuench_CreatesViewWithDataAndIndex()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();

        EnsureViewDropped(cmd);
        RunMaterializedViewQuench(cmd, ViewDefinitionWithIndex());

        // Verify materialized view exists
        cmd.CommandText = "SELECT COUNT(*) FROM pg_matviews WHERE schemaname = 'public' AND matviewname = 'mv_test'";
        Assert.That((long)cmd.ExecuteScalar()!, Is.EqualTo(1), "Materialized view should exist");

        // Verify index exists
        cmd.CommandText = "SELECT COUNT(*) FROM pg_indexes WHERE schemaname = 'public' AND tablename = 'mv_test' AND indexname = 'ix_mv_test_id'";
        Assert.That((long)cmd.ExecuteScalar()!, Is.EqualTo(1), "Index should exist on materialized view");

        // Verify data is populated
        cmd.CommandText = "SELECT COUNT(*) FROM public.mv_test";
        Assert.That((long)cmd.ExecuteScalar()!, Is.EqualTo(2), "Materialized view should have 2 rows");

        // Verify index is unique
        cmd.CommandText = @"
SELECT idx.indisunique
  FROM pg_class c
  JOIN pg_index idx ON idx.indrelid = c.oid
  JOIN pg_class i ON i.oid = idx.indexrelid AND i.relname = 'ix_mv_test_id'
  WHERE c.relname = 'mv_test'
    AND c.relnamespace = (SELECT oid FROM pg_namespace WHERE nspname = 'public')";
        Assert.That(cmd.ExecuteScalar() as bool?, Is.True, "Index should be unique");

        conn.Close();
    }

    [Test]
    public void ReQuench_WithNoChanges_ViewStillExistsWithCorrectData()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();

        EnsureViewExists(cmd);

        // Re-quench with the same definition — use the PostgreSQL-stored definition
        // to ensure the diff comparison matches and no rebuild occurs
        var storedDef = GetStoredDefinition(cmd, "mv_test");
        RunMaterializedViewQuench(cmd, BuildViewJson("mv_test", "public", storedDef, true, ViewIndexJson_IdOnly()));

        // Verify the view still exists
        cmd.CommandText = "SELECT COUNT(*) FROM pg_matviews WHERE schemaname = 'public' AND matviewname = 'mv_test'";
        Assert.That((long)cmd.ExecuteScalar()!, Is.EqualTo(1), "Materialized view should still exist");

        // Verify data still present
        cmd.CommandText = "SELECT COUNT(*) FROM public.mv_test";
        Assert.That((long)cmd.ExecuteScalar()!, Is.EqualTo(2), "Data should still be present");

        // Verify index still exists
        cmd.CommandText = "SELECT COUNT(*) FROM pg_indexes WHERE schemaname = 'public' AND tablename = 'mv_test' AND indexname = 'ix_mv_test_id'";
        Assert.That((long)cmd.ExecuteScalar()!, Is.EqualTo(1), "Index should still exist");

        conn.Close();
    }

    [Test]
    public void ReQuench_WithNoChanges_DoesNotRebuildView()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();

        EnsureViewExists(cmd);

        // Use stored definition so the procedure's diff comparison matches
        var storedDef = GetStoredDefinition(cmd, "mv_test");

        // Record OID before re-quench
        cmd.CommandText = @"
SELECT c.oid FROM pg_class c
  JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = 'public'
  WHERE c.relname = 'mv_test' AND c.relkind = 'm'";
        var oidBefore = cmd.ExecuteScalar();

        RunMaterializedViewQuench(cmd, BuildViewJson("mv_test", "public", storedDef, true, ViewIndexJson_IdOnly()));

        // Verify OID is unchanged (view was NOT dropped and recreated)
        cmd.CommandText = @"
SELECT c.oid FROM pg_class c
  JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = 'public'
  WHERE c.relname = 'mv_test' AND c.relkind = 'm'";
        var oidAfter = cmd.ExecuteScalar();
        Assert.That(oidAfter, Is.EqualTo(oidBefore), "View OID should be unchanged (no-op re-quench)");

        conn.Close();
    }

    // #242. The test above deliberately feeds the STORED definition back in so the diff matches -- which means
    // it cannot see the thing a user actually hits: PostgreSQL rewrites a matview body when it stores it
    // (schema-qualifying, re-aliasing, re-casing), so a body authored by hand never matches the catalog and the
    // view is dropped and rebuilt on every deploy. Rebuilding a materialized view re-runs its query, so this is
    // not a cosmetic churn. This authors the body the way a person writes it and asserts the view is left alone.
    [Test]
    public void ReQuench_WithANaturallyAuthoredDefinition_DoesNotRebuildView()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();

        EnsureViewDropped(cmd);
        var authored = "SELECT id, name, amount FROM public.mvq_test_source";
        RunMaterializedViewQuench(cmd, BuildViewJson("mv_test", "public", authored, true, ViewIndexJson_IdOnly()));

        cmd.CommandText = @"
SELECT c.oid FROM pg_class c
  JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = 'public'
  WHERE c.relname = 'mv_test' AND c.relkind = 'm'";
        var oidBefore = cmd.ExecuteScalar();
        Assert.That(oidBefore, Is.Not.Null, "setup: the view must exist after the first deploy");

        for (var pass = 2; pass <= 3; pass++)
        {
            RunMaterializedViewQuench(cmd, BuildViewJson("mv_test", "public", authored, true, ViewIndexJson_IdOnly()));
            cmd.CommandText = @"
SELECT c.oid FROM pg_class c
  JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = 'public'
  WHERE c.relname = 'mv_test' AND c.relkind = 'm'";
            Assert.That(cmd.ExecuteScalar(), Is.EqualTo(oidBefore),
                $"pass {pass}: the materialized view was rebuilt for an unchanged declaration, which re-runs its query");
        }

        conn.Close();
    }

    // A mapping row written under another server version is stale, not wrong: the view must be left alone (a
    // rebuild re-runs the query), the row refreshed, and the re-baseline reported rather than done silently.
    [Test]
    public void ReQuench_AfterAnEngineVersionChange_ReBaselines_WithoutRebuilding_AndSaysSo()
    {
        using var conn = (Npgsql.NpgsqlConnection)DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        var notices = new System.Collections.Generic.List<string>();
        conn.Notice += (_, e) => notices.Add(e.Notice.MessageText);
        using var cmd = conn.CreateCommand();

        EnsureViewDropped(cmd);
        var json = BuildViewJson("mv_test", "public", "SELECT id, name, amount FROM public.mvq_test_source", true, ViewIndexJson_IdOnly());
        RunMaterializedViewQuench(cmd, json);

        const string oidSql = "SELECT c.oid FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = 'public' WHERE c.relname = 'mv_test' AND c.relkind = 'm'";
        cmd.CommandText = oidSql;
        var oidBefore = cmd.ExecuteScalar();

        cmd.CommandText = @"UPDATE ""SchemaSmith"".""ExpressionMap"" SET ""EngineVersion"" = 'from-another-server'
                             WHERE ""ObjectKind"" = 'MATVIEW' AND ""ObjectName"" = 'mv_test'";
        Assert.That(cmd.ExecuteNonQuery(), Is.EqualTo(1), "setup: the view's mapping row must exist to go stale");

        notices.Clear();
        RunMaterializedViewQuench(cmd, json);

        cmd.CommandText = oidSql;
        var oidAfter = cmd.ExecuteScalar();
        cmd.CommandText = @"SELECT COUNT(*) FROM ""SchemaSmith"".""ExpressionMap"" WHERE ""ObjectKind"" = 'MATVIEW' AND ""ObjectName"" = 'mv_test' AND ""EngineVersion"" = 'from-another-server'";
        var stale = Convert.ToInt64(cmd.ExecuteScalar());
        Assert.Multiple(() =>
        {
            Assert.That(oidAfter, Is.EqualTo(oidBefore), "a stale context must re-baseline, never rebuild");
            Assert.That(stale, Is.Zero, "the row must carry the current server version");
            Assert.That(notices.FindAll(n => n.Contains("Re-baselined 1 recorded materialized view")), Has.Count.EqualTo(1),
                "the re-baseline must be reported: " + string.Join(" | ", notices.FindAll(n => n.Contains("aseline"))));
        });
        conn.Close();
    }

    [Test]
    public void DefinitionChange_TriggersRebuild()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();

        EnsureViewExists(cmd);

        // Record OID before
        cmd.CommandText = @"
SELECT c.oid FROM pg_class c
  JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = 'public'
  WHERE c.relname = 'mv_test' AND c.relkind = 'm'";
        var oidBefore = cmd.ExecuteScalar();

        // Call with modified definition (added WHERE clause)
        RunMaterializedViewQuench(cmd, ViewDefinitionWithWhereClause());

        // Verify view still exists
        cmd.CommandText = "SELECT COUNT(*) FROM pg_matviews WHERE schemaname = 'public' AND matviewname = 'mv_test'";
        Assert.That((long)cmd.ExecuteScalar()!, Is.EqualTo(1), "Materialized view should exist after rebuild");

        // Verify OID changed (view was dropped and recreated)
        cmd.CommandText = @"
SELECT c.oid FROM pg_class c
  JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = 'public'
  WHERE c.relname = 'mv_test' AND c.relkind = 'm'";
        var oidAfter = cmd.ExecuteScalar();
        Assert.That(oidAfter, Is.Not.EqualTo(oidBefore), "View OID should change (definition changed triggers rebuild)");

        // Verify data reflects new definition (both rows have amount > 50)
        cmd.CommandText = "SELECT COUNT(*) FROM public.mv_test";
        Assert.That((long)cmd.ExecuteScalar()!, Is.EqualTo(2), "Filtered view should have 2 rows (both > 50)");

        // Verify the definition in pg_matviews contains the WHERE clause
        cmd.CommandText = "SELECT definition FROM pg_matviews WHERE schemaname = 'public' AND matviewname = 'mv_test'";
        var definition = cmd.ExecuteScalar()?.ToString() ?? "";
        Assert.That(definition.ToUpperInvariant(), Does.Contain("WHERE"), "Definition should contain WHERE clause");

        conn.Close();
    }

    [Test]
    public void IndexOnlyChange_DoesNotRebuildView()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();

        EnsureViewExists(cmd);

        // Use stored definition to ensure no definition diff
        var storedDef = GetStoredDefinition(cmd, "mv_test");

        // Record OID before
        cmd.CommandText = @"
SELECT c.oid FROM pg_class c
  JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = 'public'
  WHERE c.relname = 'mv_test' AND c.relkind = 'm'";
        var oidBefore = cmd.ExecuteScalar();

        // Call with same definition but an additional index
        RunMaterializedViewQuench(cmd, BuildViewJson("mv_test", "public", storedDef, true, ViewIndexJson_IdAndName()));

        // Verify view OID is unchanged (view was NOT rebuilt)
        cmd.CommandText = @"
SELECT c.oid FROM pg_class c
  JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = 'public'
  WHERE c.relname = 'mv_test' AND c.relkind = 'm'";
        var oidAfter = cmd.ExecuteScalar();
        Assert.That(oidAfter, Is.EqualTo(oidBefore), "View OID should be unchanged (index-only change)");

        // Verify the new index exists
        cmd.CommandText = "SELECT COUNT(*) FROM pg_indexes WHERE schemaname = 'public' AND tablename = 'mv_test' AND indexname = 'ix_mv_test_name'";
        Assert.That((long)cmd.ExecuteScalar()!, Is.EqualTo(1), "New index should exist");

        // Verify the original index still exists
        cmd.CommandText = "SELECT COUNT(*) FROM pg_indexes WHERE schemaname = 'public' AND tablename = 'mv_test' AND indexname = 'ix_mv_test_id'";
        Assert.That((long)cmd.ExecuteScalar()!, Is.EqualTo(1), "Original index should still exist");

        conn.Close();
    }

    // #242: a materialized view index compares its declared columns to the catalog, which reports them unquoted
    // and without default sort options. Authored quoted, or with an explicit ASC, the index never matched and was
    // dropped and rebuilt on every quench.
    [TestCase(@"\""id\""")]
    [TestCase("id ASC")]
    [TestCase("id DESC NULLS FIRST")]
    public void ReQuench_WithAQuotedOrExplicitlyOrderedIndexColumn_DoesNotRebuildTheIndex(string indexColumns)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();

        EnsureViewExists(cmd);
        var storedDef = GetStoredDefinition(cmd, "mv_test");
        var indexes = @"[{""Name"":""ix_mv_test_id"",""Unique"":true,""IndexColumns"":""" + indexColumns + @""",""AccessMethod"":""btree"",""FillFactor"":90}]";
        var json = BuildViewJson("mv_test", "public", storedDef, true, indexes);
        RunMaterializedViewQuench(cmd, json);

        long IndexOid()
        {
            cmd.CommandText = "SELECT COALESCE((SELECT oid::bigint FROM pg_class WHERE relname = 'ix_mv_test_id' AND relkind = 'i'), 0)";
            return Convert.ToInt64(cmd.ExecuteScalar());
        }

        var first = IndexOid();
        Assert.That(first, Is.Not.Zero, "setup: the index must exist");
        RunMaterializedViewQuench(cmd, json);
        Assert.That(IndexOid(), Is.EqualTo(first), $"the index authored as '{indexColumns}' was rebuilt for an unchanged declaration");

        conn.Close();
    }

    [Test]
    public void EmptyArray_DropsView()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();

        EnsureViewExists(cmd);

        // Verify the view exists before
        cmd.CommandText = "SELECT COUNT(*) FROM pg_matviews WHERE schemaname = 'public' AND matviewname = 'mv_test'";
        Assert.That((long)cmd.ExecuteScalar()!, Is.EqualTo(1), "Materialized view should exist before drop test");

        // Call with empty array
        RunMaterializedViewQuench(cmd, "[]");

        // Verify the view was dropped
        cmd.CommandText = "SELECT COUNT(*) FROM pg_matviews WHERE schemaname = 'public' AND matviewname = 'mv_test'";
        Assert.That((long)cmd.ExecuteScalar()!, Is.EqualTo(0), "Materialized view should be dropped");

        // Verify ownership entry was cleaned up
        cmd.CommandText = @"SELECT COUNT(*) FROM ""SchemaSmith"".""ProductOwnership"" WHERE ""TableName"" = 'mv_test' AND ""ProductName"" = 'MvQuenchTests'";
        Assert.That((long)cmd.ExecuteScalar()!, Is.EqualTo(0), "Ownership entry should be removed");

        conn.Close();
    }

    [Test]
    public void InitialQuench_SetsOwnership()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();

        EnsureViewDropped(cmd);
        RunMaterializedViewQuench(cmd, ViewDefinitionWithIndex());

        // Verify ownership entry exists with correct product name
        cmd.CommandText = @"SELECT STRING_AGG(COALESCE(""IndexName"", 'the view'), ', ' ORDER BY ""IndexName"" NULLS FIRST) FROM ""SchemaSmith"".""ProductOwnership"" WHERE ""TableName"" = 'mv_test' AND ""ProductName"" = 'MvQuenchTests'";
        Assert.That(cmd.ExecuteScalar(), Is.EqualTo("the view, ix_mv_test_id"), "the view and its index are recorded for the product");

        conn.Close();
    }

    [Test]
    public void IndexRemoval_RemovesIndex()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();

        EnsureViewExists(cmd);

        // First, add a second index by quenching with two indexes (using stored definition for no-rebuild)
        var storedDef = GetStoredDefinition(cmd, "mv_test");
        RunMaterializedViewQuench(cmd, BuildViewJson("mv_test", "public", storedDef, true, ViewIndexJson_IdAndName()));

        // Verify both indexes exist
        cmd.CommandText = "SELECT COUNT(*) FROM pg_indexes WHERE schemaname = 'public' AND tablename = 'mv_test' AND indexname = 'ix_mv_test_name'";
        Assert.That((long)cmd.ExecuteScalar()!, Is.EqualTo(1), "Second index should exist before removal");

        // Record OID before
        cmd.CommandText = @"
SELECT c.oid FROM pg_class c
  JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = 'public'
  WHERE c.relname = 'mv_test' AND c.relkind = 'm'";
        var oidBefore = cmd.ExecuteScalar();

        // Re-quench with only the first index (removing the second)
        storedDef = GetStoredDefinition(cmd, "mv_test");
        RunMaterializedViewQuench(cmd, BuildViewJson("mv_test", "public", storedDef, true, ViewIndexJson_IdOnly()));

        // Verify the removed index no longer exists
        cmd.CommandText = "SELECT COUNT(*) FROM pg_indexes WHERE schemaname = 'public' AND tablename = 'mv_test' AND indexname = 'ix_mv_test_name'";
        Assert.That((long)cmd.ExecuteScalar()!, Is.EqualTo(0), "Removed index should no longer exist");

        // Verify the remaining index still exists
        cmd.CommandText = "SELECT COUNT(*) FROM pg_indexes WHERE schemaname = 'public' AND tablename = 'mv_test' AND indexname = 'ix_mv_test_id'";
        Assert.That((long)cmd.ExecuteScalar()!, Is.EqualTo(1), "Remaining index should still exist");

        // Verify view OID is unchanged (index-only change should not rebuild view)
        cmd.CommandText = @"
SELECT c.oid FROM pg_class c
  JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = 'public'
  WHERE c.relname = 'mv_test' AND c.relkind = 'm'";
        var oidAfter = cmd.ExecuteScalar();
        Assert.That(oidAfter, Is.EqualTo(oidBefore), "View OID should be unchanged (index-only change)");

        conn.Close();
    }

    [Test]
    public void OwnershipFixup_ReassignsProduct()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();

        EnsureViewExists(cmd);

        // Manually update ownership to a different product name
        cmd.CommandText = @"UPDATE ""SchemaSmith"".""ProductOwnership"" SET ""ProductName"" = 'WrongProduct' WHERE ""TableName"" = 'mv_test'";
        cmd.ExecuteNonQuery();

        // Verify it was changed
        cmd.CommandText = @"SELECT ""ProductName"" FROM ""SchemaSmith"".""ProductOwnership"" WHERE ""TableName"" = 'mv_test'";
        Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo("WrongProduct"), "Ownership should be set to wrong product");

        // Attempting to quench under the original product should fail — validation guards against stealing views
        var storedDef = GetStoredDefinition(cmd, "mv_test");
        var ex = Assert.Throws<Npgsql.PostgresException>(() =>
            RunMaterializedViewQuench(cmd, BuildViewJson("mv_test", "public", storedDef, true, ViewIndexJson_IdOnly())));
        Assert.That(ex!.MessageText, Does.Contain("already owned by another product"), "Should reject quench for view owned by different product");

        // Fix ownership back and verify quench succeeds
        cmd.CommandText = @"UPDATE ""SchemaSmith"".""ProductOwnership"" SET ""ProductName"" = 'MvQuenchTests' WHERE ""TableName"" = 'mv_test'";
        cmd.ExecuteNonQuery();

        storedDef = GetStoredDefinition(cmd, "mv_test");
        Assert.DoesNotThrow(() =>
            RunMaterializedViewQuench(cmd, BuildViewJson("mv_test", "public", storedDef, true, ViewIndexJson_IdOnly())));

        // Verify ownership remains correct
        cmd.CommandText = @"SELECT ""ProductName"" FROM ""SchemaSmith"".""ProductOwnership"" WHERE ""TableName"" = 'mv_test'";
        Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo(_productName), "Ownership should remain with original product");

        conn.Close();
    }

    // The ownership row outlived a view dropped by hand and refused the next product to declare the name.
    [Test]
    public void AViewDroppedByHand_IsFreeForAnotherProduct()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();
        const string other = "MvQuenchOther";
        const string views = "SELECT COUNT(*) FROM pg_matviews WHERE schemaname = 'public' AND matviewname = 'mv_test'";

        EnsureViewExists(cmd);
        try
        {
            cmd.CommandText = "DROP MATERIALIZED VIEW public.mv_test";
            cmd.ExecuteNonQuery();

            var said = new System.Collections.Generic.List<string>();
            ((Npgsql.NpgsqlConnection)conn).Notice += (_, e) => said.Add(e.Notice.MessageText);
            RunMaterializedViewQuench(cmd, ViewDefinitionWithIndex(), whatIf: true, productName: other);
            Assert.That(string.Join("\n", said), Does.Contain($"public.mv_test no longer exists: creating it clears the ownership record of product [{_productName}]"));
            RunMaterializedViewQuench(cmd, ViewDefinitionWithIndex(), productName: other);

            cmd.CommandText = views;
            Assert.That((long)cmd.ExecuteScalar()!, Is.EqualTo(1), "the second product's view is created");
            cmd.CommandText = @"SELECT DISTINCT ""ProductName"" FROM ""SchemaSmith"".""ProductOwnership"" WHERE ""TableName"" = 'mv_test' AND ""IndexName"" IS NULL";
            Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo(other), "and recorded as its own");
        }
        finally
        {
            cmd.CommandText = @"DROP MATERIALIZED VIEW IF EXISTS public.mv_test; DELETE FROM ""SchemaSmith"".""ProductOwnership"" WHERE ""TableName"" = 'mv_test'";
            cmd.ExecuteNonQuery();
        }
        conn.Close();
    }

    [Test]
    public void TableQuench_DropRemovedTables_DoesNotDropMaterializedViews()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();

        // Ensure a materialized view exists with ownership registered
        EnsureViewExists(cmd);

        // Verify materialized view exists before table quench
        cmd.CommandText = "SELECT COUNT(*) FROM pg_matviews WHERE schemaname = 'public' AND matviewname = 'mv_test'";
        Assert.That((long)cmd.ExecuteScalar()!, Is.EqualTo(1), "Materialized view should exist before table quench");

        // Verify ownership is registered
        cmd.CommandText = $@"SELECT COUNT(*) FROM ""SchemaSmith"".""ProductOwnership"" WHERE ""TableName"" = 'mv_test' AND ""IndexName"" IS NULL AND ""ProductName"" = '{_productName}'";
        Assert.That((long)cmd.ExecuteScalar()!, Is.GreaterThan(0), "Materialized view ownership should be registered");

        // Run TableQuench with DropTablesRemovedFromProduct=true, passing only a regular table definition.
        // The materialized view is in ProductOwnership but NOT in the table JSON — this is the scenario
        // where the bug would cause DROP TABLE on the materialized view (error 42809).
        var tableJson = @"[{""Name"":""mvq_test_source"",""Schema"":""public"",""Columns"":[{""Name"":""id"",""DataType"":""INT4""},{""Name"":""name"",""DataType"":""VARCHAR(100)"",""Nullable"":true},{""Name"":""amount"",""DataType"":""NUMERIC(10, 2)"",""Nullable"":true}],""Indexes"":[],""ForeignKeys"":[],""CheckConstraints"":[],""ExcludeConstraints"":[],""Statistics"":[]}]";
        cmd.CommandText = $@"CALL ""SchemaSmith"".""TableQuench""(
            p_ProductName := '{_productName}',
            p_TableDefinitions := '{tableJson.Replace("'", "''")}',
            p_DropTablesRemovedFromProduct := true,
            p_DropUnknownIndexes := false
        )";
        Assert.DoesNotThrow(() => TransientRetry.Run(() => cmd.ExecuteNonQuery()), "TableQuench should not fail when materialized view exists in ProductOwnership");

        // Verify materialized view was NOT dropped
        cmd.CommandText = "SELECT COUNT(*) FROM pg_matviews WHERE schemaname = 'public' AND matviewname = 'mv_test'";
        Assert.That((long)cmd.ExecuteScalar()!, Is.EqualTo(1), "Materialized view should survive table quench with DropTablesRemovedFromProduct=true");

        conn.Close();
    }

    [Test]
    public void KindleTheForge_UpdatesProcedure_WhenBodyChanges()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();

        // Deploy initial version via KindleTheForge
        // force: the version-gated kindle would otherwise skip after the fixture's initial kindle
        ForgeKindler.KindleTheForge(cmd, Platform.PostgreSQL, forceReKindle: true);

        // Verify procedure exists
        cmd.CommandText = @"SELECT prosrc FROM pg_proc p
        JOIN pg_namespace n ON n.oid = p.pronamespace
        WHERE p.proname = 'ExecuteOrDebug' AND n.nspname = 'SchemaSmith'";
        var body1 = (string)cmd.ExecuteScalar()!;
        Assert.That(body1, Is.Not.Null.And.Not.Empty);

        // Deploy a modified version of the procedure using the same split path
        var modifiedScript = @"
CREATE OR REPLACE PROCEDURE ""SchemaSmith"".""ExecuteOrDebug""(p_Script TEXT, p_WhatIf BOOLEAN)
    LANGUAGE plpgsql
AS $$
BEGIN
    -- MODIFIED BODY FOR TEST
    IF p_Script IS NOT NULL AND LENGTH(TRIM(p_Script)) > 0 THEN
        IF p_WhatIf THEN
            RAISE NOTICE '%', p_Script;
        ELSE
            EXECUTE p_Script;
        END IF;
    END IF;
END $$;";
        foreach (var statement in PostgreSqlStatementSplitter.Split(modifiedScript))
        {
            cmd.CommandText = statement;
            cmd.ExecuteNonQuery();
        }

        // Verify body actually changed
        cmd.CommandText = @"SELECT prosrc FROM pg_proc p
        JOIN pg_namespace n ON n.oid = p.pronamespace
        WHERE p.proname = 'ExecuteOrDebug' AND n.nspname = 'SchemaSmith'";
        var body2 = (string)cmd.ExecuteScalar()!;
        Assert.That(body2, Does.Contain("MODIFIED BODY FOR TEST"), "Procedure body should reflect the updated code");
        Assert.That(body2, Is.Not.EqualTo(body1), "Body should differ from original deployment");

        // Re-deploy original via KindleTheForge to restore correct state
        // force: the version-gated kindle would otherwise skip, leaving the modified proc body in place
        ForgeKindler.KindleTheForge(cmd, Platform.PostgreSQL, forceReKindle: true);

        // Verify it went back to the original
        cmd.CommandText = @"SELECT prosrc FROM pg_proc p
        JOIN pg_namespace n ON n.oid = p.pronamespace
        WHERE p.proname = 'ExecuteOrDebug' AND n.nspname = 'SchemaSmith'";
        var body3 = (string)cmd.ExecuteScalar()!;
        Assert.That(body3, Does.Not.Contain("MODIFIED BODY FOR TEST"), "KindleTheForge should restore the original body");

        conn.Close();
    }

    // A view index added, changed or removed is recorded as a change, and WhatIf records the same changes as previews.
    // Its own view and product, so the quench cannot drop the view the other tests share.
    [Test]
    public void ViewIndexChanges_AreRecorded_TheSameUnderWhatIfAsInARealRun()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();
        const string product = "MvAuditTests";
        static string Index(string name, string column, bool unique) =>
            $@"{{""Name"":""{name}"",""Unique"":{(unique ? "true" : "false")},""IndexColumns"":""{column}"",""AccessMethod"":""btree"",""FillFactor"":90}}";
        static string View(params string[] indexes) =>
            BuildViewJson("mv_audit", "public", "SELECT id, name, amount FROM public.mvq_test_source", true, $"[{string.Join(",", indexes)}]");

        try
        {
            RunMaterializedViewQuench(cmd, View(Index("ix_mv_audit_id", "id", true), Index("ix_mv_audit_amount", "amount", false)), productName: product);
            DrainIndexAudit(cmd);

            // ix_mv_audit_id changes (dropped and re-created), ix_mv_audit_amount is removed, ix_mv_audit_name is added.
            var v2 = View(Index("ix_mv_audit_id", "id", false), Index("ix_mv_audit_name", "name", false));
            RunMaterializedViewQuench(cmd, v2, whatIf: true, productName: product);
            var previewed = DrainIndexAudit(cmd).Select(r => r.Replace("|wouldCreate", "|created").Replace("|wouldDrop", "|dropped")).ToList();
            RunMaterializedViewQuench(cmd, v2, productName: product);
            var applied = DrainIndexAudit(cmd);

            Assert.That(applied, Is.EquivalentTo(new[]
            {
                "index|public.mv_audit.ix_mv_audit_amount|dropped", "index|public.mv_audit.ix_mv_audit_id|dropped",
                "index|public.mv_audit.ix_mv_audit_id|created", "index|public.mv_audit.ix_mv_audit_name|created"
            }), "the real run must record each view index it created and dropped");
            Assert.That(previewed, Is.EquivalentTo(applied), "WhatIf must record the same view index changes");
        }
        finally
        {
            cmd.CommandText = "DROP MATERIALIZED VIEW IF EXISTS public.mv_audit";
            cmd.ExecuteNonQuery();
            conn.Close();
        }
    }

    private static List<string> DrainIndexAudit(IDbCommand cmd)
    {
        var rows = new List<string>();
        cmd.CommandText = @"SELECT ""ObjectType"" || '|' || ""ObjectName"" || '|' || ""ActionType"" FROM ""SchemaSmith"".""ChangeAudit""
                             WHERE ""SessionId"" = pg_backend_pid() AND ""ObjectType"" = 'index'";
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) rows.Add(reader.GetString(0));
        cmd.CommandText = @"DELETE FROM ""SchemaSmith"".""ChangeAudit"" WHERE ""SessionId"" = pg_backend_pid()";
        cmd.ExecuteNonQuery();
        return rows;
    }

    // An index on a materialized view compared its keys and predicate as text, and PostgreSQL stores lower(name) on a
    // varchar column as lower((name)::text) and amount > 0 as (amount > (0)::numeric) -- so the index was dropped and
    // rebuilt on every deploy. Both now go through the expression map, keyed on the view.
    private static string ExpressionIndexView(string view) =>
        BuildViewJson(view, "public", "SELECT id, name, amount FROM public.mvq_test_source", true,
            $@"[{{""Name"":""ix_{view}"",""Unique"":false,""IndexColumns"":""lower(name)"",""AccessMethod"":""btree"",""FilterExpression"":""amount > 0""}}]");

    private static string IndexOid(IDbCommand cmd, string view)
    {
        cmd.CommandText = $"SELECT COALESCE(to_regclass('public.\"ix_{view}\"')::oid::text, 'none')";
        return Convert.ToString(cmd.ExecuteScalar());
    }

    [Test]
    public void AnExpressionIndexOnAMaterializedView_IsCreatedOnce_AndLeftAlone()
    {
        var view = $"mvx_{Guid.NewGuid():N}"[..16];
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();
        try
        {
            RunMaterializedViewQuench(cmd, ExpressionIndexView(view));
            var oid = IndexOid(cmd, view);
            Assert.That(oid, Is.Not.EqualTo("none"), "setup");
            var messages = new System.Collections.Generic.List<string>();
            ((Npgsql.NpgsqlConnection)conn).Notice += (_, e) => messages.Add(e.Notice.MessageText);

            RunMaterializedViewQuench(cmd, ExpressionIndexView(view));

            Assert.Multiple(() =>
            {
                Assert.That(IndexOid(cmd, view), Is.EqualTo(oid), "the index was not rebuilt");
                Assert.That(messages, Has.None.Contains("on a scratch copy"), "the run that created it recorded it");
            });
        }
        finally
        {
            cmd.CommandText = $"DROP MATERIALIZED VIEW IF EXISTS public.\"{view}\"";
            cmd.ExecuteNonQuery();
        }
    }

    [Test]
    public void AMaterializedViewIndexBuiltElsewhere_IsRecorded_NotRebuilt()
    {
        var view = $"mvy_{Guid.NewGuid():N}"[..16];
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();
        try
        {
            RunMaterializedViewQuench(cmd, BuildViewJson(view, "public", "SELECT id, name, amount FROM public.mvq_test_source", true, "[]"));
            cmd.CommandText = $"CREATE INDEX \"ix_{view}\" ON public.\"{view}\" (lower(name)) WHERE amount > 0";
            cmd.ExecuteNonQuery();
            var oid = IndexOid(cmd, view);

            RunMaterializedViewQuench(cmd, ExpressionIndexView(view));

            Assert.That(IndexOid(cmd, view), Is.EqualTo(oid), "verified on a copy, not rebuilt");
        }
        finally
        {
            cmd.CommandText = $"DROP MATERIALIZED VIEW IF EXISTS public.\"{view}\"";
            cmd.ExecuteNonQuery();
        }
    }

    // The call the docs show, with the parameters the previous release had.
    [TestCase("FALSE, TRUE")]
    [TestCase("p_TemplateName := '', p_SchemaName := ''")]
    [TestCase("")]
    public void TheDocumentedCall_FromAUsersScript_CreatesTheView(string more)
    {
        var view = $"mvc_{Guid.NewGuid():N}"[..16];
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();
        try
        {
            var json = BuildViewJson(view, "public", "SELECT id, name, amount FROM public.mvq_test_source", true, "[]").Replace("'", "''");
            cmd.CommandText = $"CALL \"SchemaSmith\".\"MaterializedViewQuench\"('MvDocumented', '{json}'{(more == "" ? "" : ", " + more)})";
            cmd.ExecuteNonQuery();
            cmd.CommandText = $"SELECT COUNT(*) FROM pg_matviews WHERE matviewname = '{view}'";
            Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(1));
        }
        finally
        {
            cmd.CommandText = $"DROP MATERIALIZED VIEW IF EXISTS public.\"{view}\"";
            cmd.ExecuteNonQuery();
        }
    }

    private void RunMaterializedViewQuench(IDbCommand cmd, string viewDefinitionsJson, bool whatIf = false, string productName = null)
    {
        cmd.CommandTimeout = 300;
        cmd.CommandText = $@"CALL ""SchemaSmith"".""MaterializedViewQuench""(
  '{productName ?? _productName}',
  '{viewDefinitionsJson.Replace("'", "''")}',
  {(whatIf ? "true" : "false")},
  true,
  '',
  '',
  true,
  true,
  false,
  false,
  '[]'
);";
        var retry = true;
        var tries = 0;
        while (retry && tries++ < 10)
        {
            try
            {
                TransientRetry.Run(() => cmd.ExecuteNonQuery());
                retry = false;
            }
            catch (Exception e)
            {
                if (!e.Message.Contains("deadlock detected", StringComparison.OrdinalIgnoreCase)) throw;
                Thread.Sleep(1000);
            }
        }
    }

    /// <summary>
    /// Reads the definition back from pg_matviews as PostgreSQL stores it.
    /// The procedure compares the input definition against this stored text,
    /// so using the stored form ensures the diff check works correctly.
    /// </summary>
    private static string GetStoredDefinition(IDbCommand cmd, string viewName)
    {
        cmd.CommandText = $"SELECT TRIM(definition) FROM pg_matviews WHERE schemaname = 'public' AND matviewname = '{viewName}'";
        return cmd.ExecuteScalar()?.ToString() ?? "";
    }

    private static string BuildViewJson(string name, string schema, string definition, bool withData, string indexesJson)
    {
        // Escape the definition for JSON embedding
        var escapedDef = definition.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", " ").Replace("\r", "");
        return $@"[{{""Name"":""{name}"",""Schema"":""{schema}"",""Definition"":""{escapedDef}"",""WithData"":{(withData ? "true" : "false")},""Indexes"":{indexesJson}}}]";
    }

    private static string ViewIndexJson_IdOnly()
    {
        return @"[{""Name"":""ix_mv_test_id"",""Unique"":true,""IndexColumns"":""id"",""AccessMethod"":""btree"",""FillFactor"":90}]";
    }

    private static string ViewIndexJson_IdAndName()
    {
        return @"[{""Name"":""ix_mv_test_id"",""Unique"":true,""IndexColumns"":""id"",""AccessMethod"":""btree"",""FillFactor"":90},{""Name"":""ix_mv_test_name"",""Unique"":false,""IndexColumns"":""name"",""AccessMethod"":""btree"",""FillFactor"":90}]";
    }

    private static string ViewDefinitionWithIndex()
    {
        return @"[{""Name"":""mv_test"",""Schema"":""public"",""Definition"":""SELECT id, name, amount FROM public.mvq_test_source"",""WithData"":true,""Indexes"":[{""Name"":""ix_mv_test_id"",""Unique"":true,""IndexColumns"":""id"",""AccessMethod"":""btree"",""FillFactor"":90}]}]";
    }

    private static string ViewDefinitionWithWhereClause()
    {
        return @"[{""Name"":""mv_test"",""Schema"":""public"",""Definition"":""SELECT id, name, amount FROM public.mvq_test_source WHERE amount > 50"",""WithData"":true,""Indexes"":[{""Name"":""ix_mv_test_id"",""Unique"":true,""IndexColumns"":""id"",""AccessMethod"":""btree"",""FillFactor"":90}]}]";
    }

    /// <summary>
    /// Ensures mv_test exists with the standard definition and single index.
    /// Idempotent — safe to call whether the view exists or not.
    /// </summary>
    private void EnsureViewExists(IDbCommand cmd)
    {
        RunMaterializedViewQuench(cmd, ViewDefinitionWithIndex());
    }

    /// <summary>
    /// Drops mv_test if it exists by quenching with an empty array.
    /// </summary>
    private void EnsureViewDropped(IDbCommand cmd)
    {
        RunMaterializedViewQuench(cmd, "[]");
    }

    // A materialized view's index carries the same extras as a table's: storage parameters, a fill factor written only
    // when declared, and an operator class or collation in the key. Declared, they are written; a redeploy is a no-op;
    // a changed storage parameter replaces the index.
    [Test]
    public void IndexExtras_AreWritten_AndRedeployAsANoOp()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();

        static string Definition(string pagesPerRange) =>
            @"[{""Name"":""mv_test"",""Schema"":""public"",""Definition"":""SELECT id, name, amount FROM public.mvq_test_source"",""WithData"":true,""Indexes"":[" +
            @"{""Name"":""ix_mv_test_brin"",""AccessMethod"":""brin"",""IndexColumns"":""id"",""StorageParameters"":{""pages_per_range"":""" + pagesPerRange + @"""}}," +
            @"{""Name"":""ix_mv_test_name"",""IndexColumns"":""name COLLATE \""C\"" text_pattern_ops"",""FillFactor"":70}]}]";
        string State(string index)
        {
            cmd.CommandText = $"SELECT i.oid::text || '|' || pg_get_indexdef(i.oid) || '|' || COALESCE(array_to_string(i.reloptions, ','), '-') FROM pg_class i WHERE i.relname = '{index}' AND i.relkind = 'i'";
            return cmd.ExecuteScalar()?.ToString() ?? "";
        }

        EnsureViewDropped(cmd);
        RunMaterializedViewQuench(cmd, Definition("16"));
        var brin = State("ix_mv_test_brin");
        var name = State("ix_mv_test_name");
        Assert.Multiple(() =>
        {
            Assert.That(brin, Does.EndWith("|pages_per_range=16"), brin);
            Assert.That(name, Does.Contain("(name COLLATE \"C\" text_pattern_ops)").And.EndWith("|fillfactor=70"), name);
        });

        RunMaterializedViewQuench(cmd, Definition("16"));
        Assert.Multiple(() =>
        {
            Assert.That(State("ix_mv_test_brin"), Is.EqualTo(brin), "the redeploy neither dropped nor altered the brin index");
            Assert.That(State("ix_mv_test_name"), Is.EqualTo(name), "the redeploy neither dropped nor altered the collated index");
        });

        RunMaterializedViewQuench(cmd, Definition("32"));
        var changed = State("ix_mv_test_brin");
        Assert.Multiple(() =>
        {
            Assert.That(changed, Does.EndWith("|pages_per_range=32"), changed);
            Assert.That(changed.Split('|')[0], Is.Not.EqualTo(brin.Split('|')[0]), "a changed storage parameter replaces the index");
        });
        EnsureViewDropped(cmd);
    }

    [Test]
    public void WithNoData_CreatesEmptyMaterializedView()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();

        EnsureViewDropped(cmd);

        var viewJson = BuildViewJson("mv_test", "public",
            "SELECT id, name, amount FROM public.mvq_test_source",
            withData: false, ViewIndexJson_IdOnly());
        RunMaterializedViewQuench(cmd, viewJson);

        // Verify materialized view exists
        cmd.CommandText = "SELECT COUNT(*) FROM pg_matviews WHERE schemaname = 'public' AND matviewname = 'mv_test'";
        Assert.That((long)cmd.ExecuteScalar()!, Is.EqualTo(1), "Materialized view should exist");

        // Verify no data was populated — querying a WITH NO DATA view requires ispopulated check
        cmd.CommandText = "SELECT ispopulated FROM pg_matviews WHERE schemaname = 'public' AND matviewname = 'mv_test'";
        Assert.That(cmd.ExecuteScalar(), Is.EqualTo(false), "Materialized view should not be populated (WITH NO DATA)");

        conn.Close();
    }

    [Test]
    public void WithData_PopulatesMaterializedView()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();

        EnsureViewDropped(cmd);

        var viewJson = BuildViewJson("mv_test", "public",
            "SELECT id, name, amount FROM public.mvq_test_source",
            withData: true, ViewIndexJson_IdOnly());
        RunMaterializedViewQuench(cmd, viewJson);

        // Verify view is populated
        cmd.CommandText = "SELECT ispopulated FROM pg_matviews WHERE schemaname = 'public' AND matviewname = 'mv_test'";
        Assert.That(cmd.ExecuteScalar(), Is.EqualTo(true), "Materialized view should be populated (WITH DATA)");

        // Verify actual data exists
        cmd.CommandText = "SELECT COUNT(*) FROM public.mv_test";
        Assert.That((long)cmd.ExecuteScalar()!, Is.GreaterThan(0), "Materialized view should contain data");

        conn.Close();
    }

    [Test]
    public void DefinitionChange_KeepsPrivilegesOwnerAndComments_OnTheRecreatedView()
    {
        var role = "mv_perm_" + Guid.NewGuid().ToString("N")[..8];
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();
        try
        {
            EnsureViewDropped(cmd);
            EnsureViewExists(cmd);
            cmd.CommandText = $@"
CREATE ROLE ""{role}"" NOLOGIN;
GRANT SELECT ON public.mv_test TO ""{role}"";
COMMENT ON MATERIALIZED VIEW public.mv_test IS 'kept view';
COMMENT ON COLUMN public.mv_test.id IS 'kept column';
ALTER MATERIALIZED VIEW public.mv_test OWNER TO ""{role}"";";
            cmd.ExecuteNonQuery();
            cmd.CommandText = "SELECT 'public.mv_test'::regclass::oid::bigint";
            var oidBefore = (long)cmd.ExecuteScalar()!;

            RunMaterializedViewQuench(cmd, ViewDefinitionWithWhereClause());

            cmd.CommandText = "SELECT 'public.mv_test'::regclass::oid::bigint";
            Assert.That((long)cmd.ExecuteScalar()!, Is.Not.EqualTo(oidBefore), "A definition change drops and re-creates the view; without that the assertions below are vacuous.");
            Assert.Multiple(() =>
            {
                cmd.CommandText = $"SELECT has_table_privilege('{role}', 'public.mv_test', 'SELECT')";
                Assert.That(cmd.ExecuteScalar() as bool?, Is.True, "DROP MATERIALIZED VIEW takes the ACL with it, so the re-created view has to get the grant back.");
                cmd.CommandText = "SELECT pg_get_userbyid(relowner) FROM pg_class WHERE oid = 'public.mv_test'::regclass";
                Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo(role), "The view is re-created by the deploying role, so the original owner has to be put back.");
                cmd.CommandText = "SELECT obj_description('public.mv_test'::regclass, 'pg_class')";
                Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo("kept view"), "the view comment is not in the package, so the re-create has to carry it");
                cmd.CommandText = "SELECT col_description('public.mv_test'::regclass, (SELECT attnum FROM pg_attribute WHERE attrelid = 'public.mv_test'::regclass AND attname = 'id'))";
                Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo("kept column"), "a column comment has to come across too");
            });
        }
        finally
        {
            try
            {
                cmd.CommandText = $@"DROP OWNED BY ""{role}""; DROP ROLE IF EXISTS ""{role}"";";
                cmd.ExecuteNonQuery();
            }
            catch (NpgsqlException) { /* best-effort cleanup must not mask a test result */ }
        }
        conn.Close();
    }

    private static string ViewDefinitionWithDescription(string description) =>
        ViewDefinitionWithIndex().Replace("\"Name\":\"mv_test\",", "\"Name\":\"mv_test\",\"Description\":\"" + description + "\",");

    private static string ViewComment(IDbCommand cmd)
    {
        cmd.CommandText = "SELECT obj_description('public.mv_test'::regclass, 'pg_class')";
        return cmd.ExecuteScalar() as string;
    }

    [Test]
    public void ADeclaredDescription_IsSet_ChangedInPlace_LeftAloneWhenOmitted_AndRemovedByAnEmptyString()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();
        EnsureViewDropped(cmd);

        RunMaterializedViewQuench(cmd, ViewDefinitionWithDescription("the rollup"));
        Assert.That(ViewComment(cmd), Is.EqualTo("the rollup"), "set on create");

        RunMaterializedViewQuench(cmd, ViewDefinitionWithDescription("the nightly rollup"));
        Assert.That(ViewComment(cmd), Is.EqualTo("the nightly rollup"), "a change converges in place, without a rebuild");

        RunMaterializedViewQuench(cmd, ViewDefinitionWithIndex());
        Assert.That(ViewComment(cmd), Is.EqualTo("the nightly rollup"), "omitted means the comment is not managed, so the database's stays");

        RunMaterializedViewQuench(cmd, ViewDefinitionWithDescription(""));
        Assert.That(ViewComment(cmd), Is.Null, "an empty string is the request to remove it");
        EnsureViewDropped(cmd);
    }

    private static string ViewDefinitionWithIndexDescription(string description) =>
        ViewDefinitionWithIndex().Replace("\"Name\":\"ix_mv_test_id\",", "\"Name\":\"ix_mv_test_id\",\"Description\":\"" + description + "\",");

    private static string IndexComment(IDbCommand cmd)
    {
        cmd.CommandText = "SELECT obj_description('public.ix_mv_test_id'::regclass, 'pg_class')";
        return cmd.ExecuteScalar() as string;
    }

    // An index's Description was in the generated schema and passed --Validate, but nothing deployed it.
    [Test]
    public void AnIndexDescription_IsSet_ChangedInPlace_LeftAloneWhenOmitted_AndRemovedByAnEmptyString()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();
        EnsureViewDropped(cmd);

        RunMaterializedViewQuench(cmd, ViewDefinitionWithIndexDescription("by id"));
        Assert.That(IndexComment(cmd), Is.EqualTo("by id"), "set on create");

        const string indexOid = "SELECT 'public.ix_mv_test_id'::regclass::oid::text";
        cmd.CommandText = indexOid;
        var indexBefore = cmd.ExecuteScalar() as string;
        RunMaterializedViewQuench(cmd, ViewDefinitionWithIndexDescription("by order id"));
        Assert.That(IndexComment(cmd), Is.EqualTo("by order id"), "a change converges");
        cmd.CommandText = indexOid;
        Assert.That(cmd.ExecuteScalar() as string, Is.EqualTo(indexBefore), "in place: neither the view nor its index is rebuilt for a description");

        RunMaterializedViewQuench(cmd, ViewDefinitionWithIndex());
        Assert.That(IndexComment(cmd), Is.EqualTo("by order id"), "omitted means the comment is not managed, so the database's stays");

        RunMaterializedViewQuench(cmd, ViewDefinitionWithIndexDescription(""));
        Assert.That(IndexComment(cmd), Is.Null, "an empty string is the request to remove it");
        EnsureViewDropped(cmd);
    }

    // Case and blanks are data inside a string: a change of 'a' to 'A' was read as no change, and the old view stayed.
    [TestCase("'a b'", "'A b'", true)]
    [TestCase("'a b'", "'a  b'", true)]
    [TestCase("\"Col\"", "\"COL\"", true)]
    [TestCase("SELECT", "select ", false)]
    public void AViewWhoseTextDiffersInCaseOrBlanks_IsRebuiltOnlyWhereThatChangesIt(string from, string to, bool rebuilt)
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_adminConnectionString);
        conn.Open();
        conn.ChangeDatabase(_mvTestDb);
        using var cmd = conn.CreateCommand();
        static string View(string text) => $$"""[{"Name":"mv_test","Schema":"public","Definition":{{Newtonsoft.Json.JsonConvert.ToString(text)}},"WithData":true}]""";
        object Read(string sql)
        {
            cmd.CommandText = sql;
            return cmd.ExecuteScalar();
        }
        object Oid() => Read("SELECT 'public.mv_test'::regclass::oid::bigint");

        RunMaterializedViewQuench(cmd, View("SELECT id AS \"Col\", 'a b'::text AS s FROM public.mvq_test_source"));
        // The server's own text is what an extracted package declares.
        var stored = Read("SELECT definition FROM pg_matviews WHERE schemaname = 'public' AND matviewname = 'mv_test'")!.ToString()!;
        var before = Oid();
        RunMaterializedViewQuench(cmd, View(stored));
        Assert.That(Oid(), Is.EqualTo(before), "the view's own text changes nothing");
        var changed = stored.Replace(from, to);
        Assert.That(changed, Is.Not.EqualTo(stored), "Setup: the text to change is in " + stored);

        RunMaterializedViewQuench(cmd, View(changed));

        Assert.That(Oid(), rebuilt ? Is.Not.EqualTo(before) : Is.EqualTo(before), changed);
    }
}
