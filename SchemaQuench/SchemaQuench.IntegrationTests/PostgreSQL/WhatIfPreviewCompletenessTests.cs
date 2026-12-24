// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using Schema.DataAccess;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

// --WhatIf and --Drift report only the would* rows the table-quench procedures write, so a change the deploy makes
// without one is invisible to both. Each test deploys a baseline, previews a change, then deploys it for real: the
// preview must list it, must not apply it, and the real deploy must apply it (so the change is never a no-op).
[Category("PostgreSQL")]
public class WhatIfPreviewCompletenessTests : BaseTableQuenchTests
{
    private const string Product = "WhatIfPreviewCompleteness Tests";
    private const string Tablespace = "wpc_ts";
    private const string TablespacePath = "/tmp/wpc_ts";
    private const string AccessMethod = "wpc_heap2";
    private static readonly string[] CountedActions = ["wouldCreate", "wouldModify", "wouldRename", "wouldRebuild", "wouldChange", "wouldDrop"];
    private static readonly string[] AppliedActions = ["created", "modified", "renamed", "rebuilt", "changed", "dropped"];
    private bool _tablespaceReady;
    private bool _accessMethodReady;

    private sealed record AuditRow(string Type, string Name, string Action, string Detail);

    // The rows of one object of the case's first table, or of the table itself when Item is null: the preview's counted
    // actions and the real deploy's, each exactly (a missing row, an extra one, or a drop and create where a rename belongs
    // all fail). A rename carries the old name in Detail, and a row under the old name counts too.
    private sealed record Expect(string Type, string Item, string[] Preview, string[] Deployed, string RenamedFrom = null);

    private static readonly string[] DropAndCreatePreview = ["wouldDrop", "wouldCreate"];
    private static readonly string[] DropAndCreateDeployed = ["dropped", "created"];

    private IDbConnection Open(string db)
    {
        var conn = DbConnectionFactory.ForPlatform(Platform.PostgreSQL).GetDbConnection(_connectionString);
        conn.Open();
        if (db != "postgres") conn.ChangeDatabase(db);
        return conn;
    }

    private static void Exec(IDbConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    // A second tablespace (P7) and a second table access method (P6), made the way TableQuench_PartitionedParentTests and
    // RebuildTableStorageTests make theirs; a test whose prerequisite could not be made is ignored, not failed.
    [OneTimeSetUp]
    public void CreateTablespaceAndAccessMethod()
    {
        using var maint = Open("postgres");
        using (var cmd = maint.CreateCommand())
        {
            cmd.CommandText = $"SELECT COUNT(*) FROM pg_tablespace WHERE spcname = '{Tablespace}'";
            _tablespaceReady = Convert.ToInt32(cmd.ExecuteScalar()) == 1;
        }
        if (!_tablespaceReady)
        {
            try { Exec(maint, $"COPY (SELECT 1) TO PROGRAM 'mkdir -p {TablespacePath}'"); } catch (DbException) { }
            try { Exec(maint, $"CREATE TABLESPACE {Tablespace} LOCATION '{TablespacePath}'"); _tablespaceReady = true; } catch (DbException) { }
        }
        using var main = Open(_mainDb);
        try
        {
            Exec(main, $"DROP ACCESS METHOD IF EXISTS {AccessMethod}");
            Exec(main, $"CREATE ACCESS METHOD {AccessMethod} TYPE TABLE HANDLER heap_tableam_handler");
            _accessMethodReady = true;
        }
        catch (DbException) { }
    }

    [OneTimeTearDown]
    public void DropTablespaceAndAccessMethod()
    {
        using (var main = Open(_mainDb))
            try { Exec(main, $"DROP ACCESS METHOD IF EXISTS {AccessMethod}"); } catch (DbException) { }
        if (!_tablespaceReady) return;
        using var maint = Open("postgres");
        try { Exec(maint, $"DROP TABLESPACE IF EXISTS {Tablespace}"); } catch (DbException) { }
        try { Exec(maint, $"COPY (SELECT 1) TO PROGRAM 'rmdir {TablespacePath}'"); } catch (DbException) { }
    }

    // P1
    [Test]
    public void AColumnCheckChange_IsListedByThePreview()
    {
        static string Json(string check) => $$"""
            [{ "Schema": "public", "Name": "wpc_p1c",
               "Columns": [ { "Name": "a", "DataType": "integer", "Nullable": true, "CheckExpression": "{{check}}" } ] }]
            """;
        Verify(["wpc_p1c"], Json("a > 0"), Json("a > 10"),
            "COALESCE((SELECT pg_get_constraintdef(oid) LIKE '%> 10%' FROM pg_constraint WHERE conname = 'CK_wpc_p1c_a' AND conrelid = 'public.wpc_p1c'::regclass), false)",
            new Expect("constraint", "CK_wpc_p1c_a", DropAndCreatePreview, DropAndCreateDeployed));
    }

    // P2 (modified)
    [Test]
    public void AStatisticsColumnChange_IsListedByThePreview()
    {
        static string Json(string columns) => $$"""
            [{ "Schema": "public", "Name": "wpc_p2m",
               "Columns": [ { "Name": "a", "DataType": "integer", "Nullable": true },
                            { "Name": "b", "DataType": "integer", "Nullable": true },
                            { "Name": "c", "DataType": "integer", "Nullable": true } ],
               "Statistics": [ { "Name": "st_wpc_p2m", "StatisticsColumns": "{{columns}}" } ] }]
            """;
        Verify(["wpc_p2m"], Json("a, b"), Json("a, c"),
            "EXISTS (SELECT 1 FROM pg_statistic_ext s JOIN pg_attribute a ON a.attrelid = s.stxrelid AND a.attnum = ANY (s.stxkeys::int2[]) WHERE s.stxname = 'st_wpc_p2m' AND a.attname = 'c')",
            new Expect("statistic", "st_wpc_p2m", DropAndCreatePreview, DropAndCreateDeployed));
    }

    // P2 (removed)
    [Test]
    public void ARemovedStatisticsObject_IsListedByThePreview()
    {
        const string columns = """
            [ { "Name": "a", "DataType": "integer", "Nullable": true }, { "Name": "b", "DataType": "integer", "Nullable": true } ]
            """;
        var baseline = $$"""
            [{ "Schema": "public", "Name": "wpc_p2r", "Columns": {{columns}},
               "Statistics": [ { "Name": "st_wpc_p2r", "StatisticsColumns": "a, b" } ] }]
            """;
        var changed = $$"""[{ "Schema": "public", "Name": "wpc_p2r", "Columns": {{columns}} }]""";
        Verify(["wpc_p2r"], baseline, changed,
            "NOT EXISTS (SELECT 1 FROM pg_statistic_ext WHERE stxname = 'st_wpc_p2r')",
            new Expect("statistic", "st_wpc_p2r", ["wouldDrop"], ["dropped"]));
    }

    // P3 (modified)
    [Test]
    public void AnExcludeConstraintChange_IsListedByThePreview()
    {
        static string Json(bool deferrable) => $$"""
            [{ "Schema": "public", "Name": "wpc_p3m",
               "Columns": [ { "Name": "r", "DataType": "int4range", "Nullable": true } ],
               "ExcludeConstraints": [ { "Name": "ex_wpc_p3m", "AccessMethod": "gist", "ExcludeColumns": [ { "Column": "r", "Operator": "&&" } ],
                                         "Deferrable": {{(deferrable ? "true" : "false")}} } ] }]
            """;
        Verify(["wpc_p3m"], Json(false), Json(true),
            "COALESCE((SELECT condeferrable FROM pg_constraint WHERE conname = 'ex_wpc_p3m' AND conrelid = 'public.wpc_p3m'::regclass), false)",
            new Expect("constraint", "ex_wpc_p3m", DropAndCreatePreview, DropAndCreateDeployed));
    }

    // P3 (removed)
    [Test]
    public void ARemovedExcludeConstraint_IsListedByThePreview()
    {
        const string columns = """[ { "Name": "r", "DataType": "int4range", "Nullable": true } ]""";
        var baseline = $$"""
            [{ "Schema": "public", "Name": "wpc_p3r", "Columns": {{columns}},
               "ExcludeConstraints": [ { "Name": "ex_wpc_p3r", "AccessMethod": "gist", "ExcludeColumns": [ { "Column": "r", "Operator": "&&" } ] } ] }]
            """;
        var changed = $$"""[{ "Schema": "public", "Name": "wpc_p3r", "Columns": {{columns}} }]""";
        Verify(["wpc_p3r"], baseline, changed,
            "NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ex_wpc_p3r')",
            new Expect("constraint", "ex_wpc_p3r", ["wouldDrop"], ["dropped"]));
    }

    // P4: a rename is declared by giving the same index a new name (temp_index_renames pairs by shape, not OldName).
    [TestCase("wpc_p4ix", false, "index")]
    [TestCase("wpc_p4uq", true, "constraint")]
    public void AnIndexRename_IsListedByThePreview(string table, bool uniqueConstraint, string objectType)
    {
        string Json(string indexName) => $$"""
            [{ "Schema": "public", "Name": "{{table}}",
               "Columns": [ { "Name": "a", "DataType": "integer", "Nullable": false } ],
               "Indexes": [ { "Name": "{{indexName}}", "IndexColumns": "a"{{(uniqueConstraint ? ", \"UniqueConstraint\": true" : "")}} } ] }]
            """;
        Verify([table], Json($"{table}_k_old"), Json($"{table}_k_new"),
            $"to_regclass('public.{table}_k_new') IS NOT NULL AND to_regclass('public.{table}_k_old') IS NULL",
            new Expect(objectType, $"{table}_k_new", ["wouldRename"], ["renamed"], RenamedFrom: $"{table}_k_old"), alone: true);
    }

    // P5
    [Test]
    public void AnIndexFillFactorChange_IsListedByThePreview()
    {
        static string Json(int fillFactor) => $$"""
            [{ "Schema": "public", "Name": "wpc_p5f",
               "Columns": [ { "Name": "a", "DataType": "integer", "Nullable": true } ],
               "Indexes": [ { "Name": "ix_wpc_p5f_a", "IndexColumns": "a", "FillFactor": {{fillFactor}} } ] }]
            """;
        Verify(["wpc_p5f"], Json(90), Json(70),
            "COALESCE((SELECT 'fillfactor=70' = ANY (reloptions) FROM pg_class WHERE oid = to_regclass('public.ix_wpc_p5f_a')), false)",
            new Expect("index", "ix_wpc_p5f_a", ["wouldModify"], ["modified"]));
    }

    // P5b: an index rebuilt for another change takes its new fill factor in the rebuild; nothing modifies it as well.
    [Test]
    public void AnIndexRebuiltWithANewFillFactor_IsPreviewedAsADropAndACreateOnly()
    {
        static string Json(string columns, int fillFactor) => $$"""
            [{ "Schema": "public", "Name": "wpc_p5b",
               "Columns": [ { "Name": "a", "DataType": "integer", "Nullable": true }, { "Name": "b", "DataType": "integer", "Nullable": true } ],
               "Indexes": [ { "Name": "ix_wpc_p5b", "IndexColumns": "{{columns}}", "FillFactor": {{fillFactor}} } ] }]
            """;
        Verify(["wpc_p5b"], Json("a", 90), Json("a, b", 70),
            "COALESCE((SELECT 'fillfactor=70' = ANY (reloptions) FROM pg_class WHERE oid = to_regclass('public.ix_wpc_p5b')), false)",
            new Expect("index", "ix_wpc_p5b", ["wouldDrop", "wouldCreate"], ["dropped", "created"]));
    }

    // P6
    [TestCase("wpc_p6u", "\"PersistenceType\": \"Unlogged\"", "relpersistence = 'u'")]
    [TestCase("wpc_p6r", "\"RowLevelSecurity\": true", "relrowsecurity")]
    [TestCase("wpc_p6f", "\"ForceRowLevelSecurity\": true", "relforcerowsecurity")]
    [TestCase("wpc_p6ff", "\"FillFactor\": 70", "COALESCE('fillfactor=70' = ANY (reloptions), false)")]
    public void ATableAttributeChange_IsListedByThePreview(string table, string attribute, string changedPredicate)
    {
        var t = table + "_t";
        string Json(string extra) => $$"""
            [{ "Schema": "public", "Name": "{{t}}"{{extra}},
               "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": true } ] }]
            """;
        Verify([t], Json(""), Json(", " + attribute),
            $"(SELECT {changedPredicate} FROM pg_class WHERE oid = 'public.{t}'::regclass)",
            new Expect("table", null, ["wouldModify"], ["modified"]));
    }

    // P6 (access method): ALTER TABLE ... SET ACCESS METHOD is PostgreSQL 15, and the pass skips it below that.
    [Test]
    public void ATableAccessMethodChange_IsListedByThePreview()
    {
        if (PgServerMajor() < 15) Assert.Ignore("SET ACCESS METHOD is PostgreSQL 15; the pass does not apply it below.");
        if (!_accessMethodReady) Assert.Ignore("CREATE ACCESS METHOD is not permitted on this server.");
        static string Json(string extra) => $$"""
            [{ "Schema": "public", "Name": "wpc_p6am"{{extra}},
               "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": true } ] }]
            """;
        Verify(["wpc_p6am"], Json(""), Json($", \"AccessMethod\": \"{AccessMethod}\""),
            $"(SELECT am.amname = '{AccessMethod}' FROM pg_class c JOIN pg_am am ON am.oid = c.relam WHERE c.oid = 'public.wpc_p6am'::regclass)",
            new Expect("table", null, ["wouldModify"], ["modified"]));
    }

    // P7: the parent is partitioned by hand (Partitioning omitted leaves it unmanaged); its tablespace is set, not refused.
    [Test]
    public void APartitionedTableTablespaceChange_IsListedByThePreview()
    {
        if (!_tablespaceReady) Assert.Ignore("CREATE TABLESPACE is not permitted on this server.");
        static string Json(string extra) => $$"""
            [{ "Schema": "public", "Name": "wpc_p7"{{extra}},
               "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false }, { "Name": "d", "DataType": "date", "Nullable": false } ] }]
            """;
        Run("CREATE TABLE public.wpc_p7 (id integer NOT NULL, d date NOT NULL) PARTITION BY RANGE (d); " +
            "CREATE TABLE public.wpc_p7_2025 PARTITION OF public.wpc_p7 FOR VALUES FROM ('2025-01-01') TO ('2026-01-01');",
            ["wpc_p7"], Json(""), Json($", \"Tablespace\": \"{Tablespace}\""),
            $"(SELECT t.spcname = '{Tablespace}' FROM pg_class c JOIN pg_tablespace t ON t.oid = c.reltablespace WHERE c.oid = 'public.wpc_p7'::regclass)",
            new Expect("table", null, ["wouldModify"], ["modified"]));
    }

    // P8
    [Test]
    public void AClusterOnChange_IsListedByThePreview()
    {
        static string Json(bool clustered) => $$"""
            [{ "Schema": "public", "Name": "wpc_p8",
               "Columns": [ { "Name": "a", "DataType": "integer", "Nullable": true } ],
               "Indexes": [ { "Name": "ix_wpc_p8_a", "IndexColumns": "a", "Clustered": {{(clustered ? "true" : "false")}} } ] }]
            """;
        Verify(["wpc_p8"], Json(false), Json(true),
            "COALESCE((SELECT indisclustered FROM pg_index WHERE indexrelid = to_regclass('public.ix_wpc_p8_a')), false)",
            new Expect("table", null, ["wouldModify"], ["modified"]));
    }

    // P9
    [Test]
    public void AReplicaIdentityChange_IsListedByThePreview()
    {
        static string Json(string extra) => $$"""
            [{ "Schema": "public", "Name": "wpc_p9"{{extra}},
               "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": true } ] }]
            """;
        Verify(["wpc_p9"], Json(""), Json(", \"ReplicaIdentity\": \"FULL\""),
            "(SELECT relreplident = 'f' FROM pg_class WHERE oid = 'public.wpc_p9'::regclass)",
            new Expect("table", null, ["wouldModify"], ["modified"]));
    }

    // P10: the generated column g is dropped and re-added around the type change of a; the real run audits g 'created'.
    [Test]
    public void AGeneratedColumnRebuiltByATypeChange_IsListedByThePreview()
    {
        static string Json(string type) => $$"""
            [{ "Schema": "public", "Name": "wpc_p10t",
               "Columns": [ { "Name": "a", "DataType": "{{type}}", "Nullable": true },
                            { "Name": "g", "DataType": "bigint", "Nullable": true, "Generated": "ALWAYS", "GenerationExpression": "a * 2" } ] }]
            """;
        Verify(["wpc_p10t"], Json("integer"), Json("bigint"),
            "EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'wpc_p10t' AND column_name = 'a' AND data_type = 'bigint') " +
            "AND EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'wpc_p10t' AND column_name = 'g' AND is_generated = 'ALWAYS')",
            new Expect("column", "g", DropAndCreatePreview, DropAndCreateDeployed));
    }

    // P10b: the generation expression itself changes; the preview lists what the deploy does to g, once. PostgreSQL 17 sets
    // a new expression in place and older versions drop and add the column again, and both record it as one column change.
    [Test]
    public void AGenerationExpressionChange_IsListedByThePreview()
    {
        var expected = new Expect("column", "g", ["wouldModify"], ["modified"]);
        static string Json(string expression) => $$"""
            [{ "Schema": "public", "Name": "wpc_p10b",
               "Columns": [ { "Name": "a", "DataType": "integer", "Nullable": true },
                            { "Name": "g", "DataType": "bigint", "Nullable": true, "Generated": "ALWAYS", "GenerationExpression": "{{expression}}" } ] }]
            """;
        Verify(["wpc_p10b"], Json("a * 2"), Json("a * 3"),
            "EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'wpc_p10b' AND column_name = 'g' AND generation_expression LIKE '%3%')",
            expected);
    }

    // D1
    [Test]
    public void ATableCheckChange_IsPreviewedAsDropAndCreate()
    {
        static string Json(string check) => $$"""
            [{ "Schema": "public", "Name": "wpc_d1",
               "Columns": [ { "Name": "a", "DataType": "integer", "Nullable": true } ],
               "CheckConstraints": [ { "Name": "CK_wpc_d1", "Expression": "{{check}}" } ] }]
            """;
        Verify(["wpc_d1"], Json("a > 0"), Json("a > 10"),
            "COALESCE((SELECT pg_get_constraintdef(oid) LIKE '%> 10%' FROM pg_constraint WHERE conname = 'CK_wpc_d1' AND conrelid = 'public.wpc_d1'::regclass), false)",
            new Expect("constraint", "CK_wpc_d1", DropAndCreatePreview, DropAndCreateDeployed));
    }

    // D2
    [Test]
    public void AForeignKeyChange_IsPreviewedAsDropAndCreate()
    {
        static string Json(string deleteAction) => $$"""
            [{ "Schema": "public", "Name": "wpc_d2_parent",
               "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false } ],
               "Indexes": [ { "Name": "pk_wpc_d2_parent", "PrimaryKey": true, "IndexColumns": "id" } ] },
             { "Schema": "public", "Name": "wpc_d2",
               "Columns": [ { "Name": "id", "DataType": "integer", "Nullable": false },
                            { "Name": "pid", "DataType": "integer", "Nullable": true } ],
               "ForeignKeys": [ { "Name": "fk_wpc_d2", "Columns": "pid", "RelatedTable": "wpc_d2_parent", "RelatedTableSchema": "public",
                                  "RelatedColumns": "id", "DeleteAction": "{{deleteAction}}" } ] }]
            """;
        Verify(["wpc_d2", "wpc_d2_parent"], Json(""), Json("CASCADE"),
            "COALESCE((SELECT confdeltype = 'c' FROM pg_constraint WHERE conname = 'fk_wpc_d2' AND conrelid = 'public.wpc_d2'::regclass), false)",
            new Expect("foreignKey", "fk_wpc_d2", DropAndCreatePreview, DropAndCreateDeployed));
    }

    // IO1-IO5: the index-only path records the index changes the table quench does. A statistics object the package no
    // longer declares stays: by-absence removal of statistics belongs to the full quench.
    [Test]
    public void AnIndexRename_IsListedByTheIndexOnlyPreview()
    {
        static string Json(string indexName) => $$"""
            [{ "Schema": "public", "Name": "wpc_io1",
               "Columns": [ { "Name": "a", "DataType": "integer", "Nullable": false } ],
               "Indexes": [ { "Name": "{{indexName}}", "IndexColumns": "a" } ] }]
            """;
        VerifyIndexOnly(["wpc_io1"], Json("wpc_io1_k_old"), Json("wpc_io1_k_new"),
            "to_regclass('public.wpc_io1_k_new') IS NOT NULL AND to_regclass('public.wpc_io1_k_old') IS NULL",
            ["index | public.wpc_io1.wpc_io1_k_new | renamed"],
            new Expect("index", "wpc_io1_k_new", ["wouldRename"], ["renamed"], RenamedFrom: "wpc_io1_k_old"));
    }

    [Test]
    public void AnIndexFillFactorChange_IsListedByTheIndexOnlyPreview()
    {
        static string Json(int fillFactor) => $$"""
            [{ "Schema": "public", "Name": "wpc_io2",
               "Columns": [ { "Name": "a", "DataType": "integer", "Nullable": true } ],
               "Indexes": [ { "Name": "ix_wpc_io2_a", "IndexColumns": "a", "FillFactor": {{fillFactor}} } ] }]
            """;
        VerifyIndexOnly(["wpc_io2"], Json(90), Json(70),
            "COALESCE((SELECT 'fillfactor=70' = ANY (reloptions) FROM pg_class WHERE oid = to_regclass('public.ix_wpc_io2_a')), false)",
            ["index | public.wpc_io2.ix_wpc_io2_a | modified"],
            new Expect("index", "ix_wpc_io2_a", ["wouldModify"], ["modified"]));
    }

    [Test]
    public void AChangedIndex_IsPreviewedAsDropAndCreateByTheIndexOnlyPreview()
    {
        static string Json(string columns) => $$"""
            [{ "Schema": "public", "Name": "wpc_io3",
               "Columns": [ { "Name": "a", "DataType": "integer", "Nullable": true }, { "Name": "b", "DataType": "integer", "Nullable": true } ],
               "Indexes": [ { "Name": "ix_wpc_io3", "IndexColumns": "{{columns}}" } ] }]
            """;
        VerifyIndexOnly(["wpc_io3"], Json("a"), Json("a, b"),
            "COALESCE((SELECT indnatts = 2 FROM pg_index WHERE indexrelid = to_regclass('public.ix_wpc_io3')), false)",
            ["index | public.wpc_io3.ix_wpc_io3 | dropped", "index | public.wpc_io3.ix_wpc_io3 | created"],
            new Expect("index", "ix_wpc_io3", DropAndCreatePreview, DropAndCreateDeployed));
    }

    [Test]
    public void AStatisticsColumnChange_IsListedByTheIndexOnlyPreview()
    {
        static string Json(string columns) => $$"""
            [{ "Schema": "public", "Name": "wpc_io4",
               "Columns": [ { "Name": "a", "DataType": "integer", "Nullable": true },
                            { "Name": "b", "DataType": "integer", "Nullable": true },
                            { "Name": "c", "DataType": "integer", "Nullable": true } ],
               "Statistics": [ { "Name": "st_wpc_io4", "StatisticsColumns": "{{columns}}" } ] }]
            """;
        VerifyIndexOnly(["wpc_io4"], Json("a, b"), Json("a, c"),
            "EXISTS (SELECT 1 FROM pg_statistic_ext s JOIN pg_attribute a ON a.attrelid = s.stxrelid AND a.attnum = ANY (s.stxkeys::int2[]) WHERE s.stxname = 'st_wpc_io4' AND a.attname = 'c')",
            ["statistic | public.wpc_io4.st_wpc_io4 | dropped", "statistic | public.wpc_io4.st_wpc_io4 | created"],
            new Expect("statistic", "st_wpc_io4", DropAndCreatePreview, DropAndCreateDeployed));
    }

    [Test]
    public void AClusterOnChange_IsListedByTheIndexOnlyPreview()
    {
        static string Json(bool clustered) => $$"""
            [{ "Schema": "public", "Name": "wpc_io5",
               "Columns": [ { "Name": "a", "DataType": "integer", "Nullable": true } ],
               "Indexes": [ { "Name": "ix_wpc_io5_a", "IndexColumns": "a", "Clustered": {{(clustered ? "true" : "false")}} } ] }]
            """;
        VerifyIndexOnly(["wpc_io5"], Json(false), Json(true),
            "COALESCE((SELECT indisclustered FROM pg_index WHERE indexrelid = to_regclass('public.ix_wpc_io5_a')), false)",
            ["table | public.wpc_io5 | modified"],
            new Expect("table", null, ["wouldModify"], ["modified"]));
    }

    // Deploys the baseline, previews the changed JSON, then deploys it for real, and asserts everything at the end so a
    // red test still says whether the change itself was real. changedSql is a boolean query: true once the change is in.
    private void Verify(string[] tables, string baselineJson, string changedJson, string changedSql, Expect expected, bool alone = false) =>
        Run(null, tables, baselineJson, changedJson, changedSql, expected, alone: alone);

    // The index-only path (a template's IndexOnlyTableQuenches): the baseline is deployed by the full quench, the
    // previews and the change by IndexOnlyQuench, called as the deploy calls it. exactDeploy lists every counted row
    // ("type | name | action") the real deploy records for these tables, and no other.
    private void VerifyIndexOnly(string[] tables, string baselineJson, string changedJson, string changedSql, string[] exactDeploy, Expect expected) =>
        Run(null, tables, baselineJson, changedJson, changedSql, expected, indexOnly: true, exactDeploy: exactDeploy);

    private void IndexOnlyQuench(IDbCommand cmd, string json, bool whatIf)
    {
        var flag = whatIf ? "true" : "false";
        cmd.CommandText = $"""
            CALL "SchemaSmith"."IndexOnlyQuench"(p_ProductName := '{Product}', p_TableDefinitions := '{json.Replace("'", "''")}', p_WhatIf := {flag});
            CALL "SchemaSmith"."ReplicaIdentityQuench"(p_WhatIf := {flag});
            CALL "SchemaSmith"."FixupIndexOwnership"(p_ProductName := '{Product}', p_WhatIf := {flag});
            """;
        TransientRetry.Run(() => cmd.ExecuteNonQuery());
    }

    // The deploys are what these tests cost, so the cases of one path (the full quench and the index-only one) share a package
    // and its four deploys.
    private sealed record Case(string SetupSql, string[] Tables, string Baseline, string Changed, string ChangedSql, bool IndexOnly);

    private sealed class Seen
    {
        public bool ChangedBefore, ChangedByPreview, ChangedByDeploy;
        public List<AuditRow> Noise, PackageNoise, Preview, Deployed;
    }

    private SharedPackages<Case, Seen> _packages;

    private SharedPackages<Case, Seen> Packages => _packages ??= new SharedPackages<Case, Seen>(this, c => c.Tables, c => c.IndexOnly, Deploy,
        nameof(AChangedObject_IsPrintedAsCreatedByThePreview), nameof(APreviewThatAddsAPartition_PrintsNoChangeRow), nameof(EveryPackage_Deploys),
        nameof(APreviewOfEveryUnchangedBaseline_ListsNothing));

    [Test]
    public void EveryPackage_Deploys() =>
        Assert.That(Packages.All().Select(p => p.Failure), Has.All.Null, "each case of that package deployed alone instead");

    // Each case asserts this of its own tables; here a row that names none of them counts too.
    [Test]
    public void APreviewOfEveryUnchangedBaseline_ListsNothing()
    {
        var noise = Packages.All().SelectMany(p => p.Seen.Take(1)).SelectMany(s => s.PackageNoise).ToList();
        Assert.That(noise, Is.Empty, $"re-previewing the unchanged baselines listed changes: {Describe(noise)}");
    }

    private List<Seen> Deploy(IReadOnlyList<Case> cases)
    {
        var indexOnly = cases[0].IndexOnly;
        var seen = cases.Select(_ => new Seen()).ToList();
        void Each(Action<Case, Seen> read)
        {
            for (var i = 0; i < cases.Count; i++) read(cases[i], seen[i]);
        }
        var tables = cases.SelectMany(c => c.Tables).ToArray();
        var baselineJson = Package(cases.Select(c => c.Baseline));
        var changedJson = Package(cases.Select(c => c.Changed));

        using var conn = Open(_mainDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        Cleanup(cmd, tables);
        void Quench(string json, bool whatIf)
        {
            if (indexOnly) IndexOnlyQuench(cmd, json, whatIf);
            else RunTableQuenchProc(cmd, json, productName: Product, whatIf: whatIf);
        }
        // A case alone answers for every row, as nothing else was deployed.
        List<AuditRow> RowsOf(List<AuditRow> rows, Case c) => cases.Count == 1 ? rows : rows.Where(r => c.Tables.Any(r.Name.Contains)).ToList();
        try
        {
            foreach (var setup in cases.Where(c => c.SetupSql != null)) Exec(conn, setup.SetupSql);
            RunTableQuenchProc(cmd, baselineJson, productName: Product);
            Each((c, s) => s.ChangedBefore = IsTrue(cmd, c.ChangedSql));

            ClearAudit(cmd);
            Quench(baselineJson, whatIf: true);
            var noise = ReadAudit(cmd).Where(IsCounted).ToList();
            Each((c, s) => (s.Noise, s.PackageNoise) = (RowsOf(noise, c), noise));

            ClearAudit(cmd);
            Quench(changedJson, whatIf: true);
            var preview = ReadAudit(cmd);
            Each((c, s) => (s.Preview, s.ChangedByPreview) = (RowsOf(preview, c), IsTrue(cmd, c.ChangedSql)));

            ClearAudit(cmd);
            Quench(changedJson, whatIf: false);
            var deployed = ReadAudit(cmd);
            Each((c, s) => (s.Deployed, s.ChangedByDeploy) = (RowsOf(deployed, c), IsTrue(cmd, c.ChangedSql)));
            return seen;
        }
        finally
        {
            Cleanup(cmd, tables);
            ClearAudit(cmd);
        }
    }

    // alone deploys the case in a package of its own.
    private void Run(string setupSql, string[] tables, string baselineJson, string changedJson, string changedSql, Expect expected,
        bool indexOnly = false, string[] exactDeploy = null, bool alone = false)
    {
        var declared = new Case(setupSql, tables, baselineJson, changedJson, changedSql, indexOnly);
        if (Packages.Declares(declared, alone)) return;
        var seen = alone ? Deploy([declared])[0] : Packages.SeenBy(declared);
        var (preview, deployed) = (seen.Preview, seen.Deployed);

        string NameOf(string item) => $"public.{tables[0]}" + (item == null ? "" : $".{item}");
        var name = NameOf(expected.Item);
        var renamedFrom = expected.RenamedFrom == null ? null : NameOf(expected.RenamedFrom);
        bool Names(AuditRow r) => r.Type == expected.Type && (r.Name == name || r.Name == renamedFrom);
        var previewed = preview.Where(r => Names(r) && IsCounted(r)).ToList();
        var applied = deployed.Where(r => Names(r) && AppliedActions.Contains(r.Action)).ToList();

        var report = $"{Environment.NewLine}  preview rows: {Describe(preview)}{Environment.NewLine}  deploy rows: {Describe(deployed)}";
        TestContext.Out.WriteLine(report);
        Assert.Multiple(() =>
        {
            Assert.That(seen.ChangedBefore, Is.False, "the baseline already has the change, so the test exercises nothing");
            Assert.That(seen.Noise, Is.Empty, $"re-previewing the unchanged baseline listed changes (churn, not the gap under test): {Describe(seen.Noise)}");
            Assert.That(previewed.Select(r => r.Action), Is.EquivalentTo(expected.Preview),
                $"the preview must list {expected.Type} {name} as exactly [{string.Join(", ", expected.Preview)}]." + report);
            Assert.That(applied.Select(r => r.Action), Is.EquivalentTo(expected.Deployed),
                $"the real deploy must record {expected.Type} {name} as exactly [{string.Join(", ", expected.Deployed)}]." + report);
            if (renamedFrom != null)
                foreach (var r in previewed.Concat(applied))
                    Assert.That(r.Detail ?? "", Does.Contain(renamedFrom),
                        $"the {r.Action} row for {r.Name} must name the old name {renamedFrom} in Detail." + report);
            // Every change the deploy records for these tables is one the preview listed, and nothing more.
            Assert.That(Twins(preview, tables, IsCounted, PreviewToApplied),
                Is.EquivalentTo(Twins(deployed, tables, r => AppliedActions.Contains(r.Action), a => a)),
                "the preview and the real deploy must list the same changes for these tables." + report);
            if (exactDeploy != null)
                Assert.That(Twins(deployed, tables, r => AppliedActions.Contains(r.Action), a => a), Is.EquivalentTo(exactDeploy),
                    "the real deploy must record exactly these rows for these tables." + report);
            Assert.That(seen.ChangedByPreview, Is.False, "the WhatIf preview applied the change");
            Assert.That(seen.ChangedByDeploy, Is.True, "the real deploy did not apply the change, so the JSON change is a no-op and the test proves nothing");
        });
    }

    private static string Package(IEnumerable<string> tableArrays) =>
        $"[{string.Join(",", tableArrays.Select(tables => tables.Trim().TrimStart('[').TrimEnd(']')))}]";

    // A changed statistic, exclusion or check was listed by the preview as dropped and created again, but the printed
    // script, which a reviewer reads, carried only the drop: the create's predicate found the object still there, as a
    // preview drops nothing. Indexes already print the create.
    [TestCase("statistic", """
        [{ "Schema": "public", "Name": "wpc_v4e", "Columns": [ { "Name": "a", "DataType": "integer", "Nullable": true }, { "Name": "b", "DataType": "integer", "Nullable": true }, { "Name": "c", "DataType": "integer", "Nullable": true } ],
           "Statistics": [ { "Name": "st_wpc_v4e", "StatisticsColumns": "a, b" } ] }]
        """, "a, b", "a, c", "CREATE STATISTICS \"public\".\"st_wpc_v4e\"", TestName = "AChangedStatistic_IsPrintedAsCreatedByThePreview")]
    [TestCase("exclusion", """
        [{ "Schema": "public", "Name": "wpc_v4e", "Columns": [ { "Name": "r", "DataType": "int4range", "Nullable": true } ],
           "ExcludeConstraints": [ { "Name": "ex_wpc_v4e", "AccessMethod": "gist", "ExcludeColumns": [ { "Column": "r", "Operator": "&&" } ], "Deferrable": false } ] }]
        """, "\"Deferrable\": false", "\"Deferrable\": true", "ADD CONSTRAINT \"ex_wpc_v4e\"", TestName = "AChangedExclusion_IsPrintedAsCreatedByThePreview")]
    [TestCase("table check", """
        [{ "Schema": "public", "Name": "wpc_v4e", "Columns": [ { "Name": "a", "DataType": "integer", "Nullable": true } ],
           "CheckConstraints": [ { "Name": "ck_wpc_v4e", "Expression": "a > 0" } ] }]
        """, "a > 0", "a > 10", "ADD CONSTRAINT \"ck_wpc_v4e\"", TestName = "AChangedTableCheck_IsPrintedAsCreatedByThePreview")]
    [TestCase("column check", """
        [{ "Schema": "public", "Name": "wpc_v4e", "Columns": [ { "Name": "a", "DataType": "integer", "Nullable": true, "CheckExpression": "a > 0" } ] }]
        """, "a > 0", "a > 10", "ADD CONSTRAINT \"CK_wpc_v4e_a\"", TestName = "AChangedColumnCheck_IsPrintedAsCreatedByThePreview")]
    public void AChangedObject_IsPrintedAsCreatedByThePreview(string kind, string baselineJson, string from, string to, string printed)
    {
        string[] tables = ["wpc_v4e"];
        using var conn = Open(_mainDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        Cleanup(cmd, tables);
        var notices = new List<string>();
        try
        {
            RunTableQuenchProc(cmd, baselineJson, productName: Product);
            ((Npgsql.NpgsqlConnection)conn).Notice += (_, e) => notices.Add(e.Notice.MessageText);
            RunTableQuenchProc(cmd, baselineJson.Replace(from, to), productName: Product, whatIf: true);
            var script = string.Join(Environment.NewLine, notices);
            Assert.That(script, Does.Contain(printed), $"{kind}: the preview printed no create for it:{Environment.NewLine}{script}");
        }
        finally
        {
            Cleanup(cmd, tables);
        }
    }

    // A preview leaves the change rows out of the script it prints by their ending (ExecuteOrDebug); a row that could end in
    // NULL); was printed as a statement the run would execute. A new partition's row did, with OnlineApply giving no form.
    [Test]
    public void APreviewThatAddsAPartition_PrintsNoChangeRow()
    {
        static string Json(bool withUs) => $$"""
            [{ "Schema": "public", "Name": "wpc_part",
               "Columns": [ { "Name": "region", "DataType": "text", "Nullable": false }, { "Name": "id", "DataType": "integer", "Nullable": false } ],
               "Partitioning": { "Method": "LIST", "Expression": "region", "Partitions": [
                 { "Name": "wpc_part_eu", "Bound": "FOR VALUES IN ('eu')" }{{(withUs ? """, { "Name": "wpc_part_us", "Bound": "FOR VALUES IN ('us')" }""" : "")}} ] } }]
            """;
        string[] tables = ["wpc_part"];
        using var conn = Open(_mainDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        Cleanup(cmd, tables);
        var notices = new List<string>();
        try
        {
            RunTableQuenchProc(cmd, Json(withUs: false), productName: Product);
            ((Npgsql.NpgsqlConnection)conn).Notice += (_, e) => notices.Add(e.Notice.MessageText);
            RunTableQuenchProc(cmd, Json(withUs: true), productName: Product, whatIf: true);
            var script = string.Join(Environment.NewLine, notices);
            Assert.Multiple(() =>
            {
                Assert.That(script, Does.Contain("PARTITION OF"), $"the preview printed no partition create:{Environment.NewLine}{script}");
                Assert.That(script, Does.Not.Contain("INSERT INTO \"SchemaSmith\".\"ChangeAudit\""), $"the preview printed a change row:{Environment.NewLine}{script}");
            });
        }
        finally
        {
            Cleanup(cmd, tables);
        }
    }

    private static void Cleanup(IDbCommand cmd, string[] tables)
    {
        var names = string.Join(", ", tables.Select(t => $"'{t}'"));
        foreach (var table in tables)
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS public.\"{table}\" CASCADE";
            cmd.ExecuteNonQuery();
        }
        cmd.CommandText = $"DELETE FROM \"SchemaSmith\".\"ProductOwnership\" WHERE \"ProductName\" = '{Product}' AND \"Schema\" = 'public' AND \"TableName\" IN ({names}); " +
                          $"DELETE FROM \"SchemaSmith\".\"ExpressionMap\" WHERE \"ObjectSchema\" = 'public' AND \"ObjectTable\" IN ({names})";
        cmd.ExecuteNonQuery();
    }

    private static bool IsCounted(AuditRow row) => CountedActions.Contains(row.Action);

    private static string PreviewToApplied(string action) => action switch
    {
        "wouldCreate" => "created", "wouldModify" => "modified", "wouldRename" => "renamed",
        "wouldRebuild" => "rebuilt", "wouldChange" => "changed", "wouldDrop" => "dropped", _ => action
    };

    private static List<string> Twins(List<AuditRow> rows, string[] tables, Func<AuditRow, bool> counts, Func<string, string> action) =>
        rows.Where(r => counts(r) && tables.Any(t => r.Name.Contains(t)))
            .Select(r => $"{r.Type} | {r.Name} | {action(r.Action)}").ToList();

    private static string Describe(IReadOnlyCollection<AuditRow> rows) =>
        rows.Count == 0 ? "(none)" : string.Join("; ", rows.Select(r => $"{r.Type}/{r.Action}/{r.Name}{(r.Detail == null ? "" : $" ({r.Detail})")}"));

    private static bool IsTrue(IDbCommand cmd, string sql)
    {
        cmd.CommandText = $"SELECT COALESCE(({sql}), false)";
        return Convert.ToBoolean(cmd.ExecuteScalar());
    }

    private static void ClearAudit(IDbCommand cmd)
    {
        cmd.CommandText = "DELETE FROM \"SchemaSmith\".\"ChangeAudit\" WHERE \"SessionId\" = pg_backend_pid()";
        cmd.ExecuteNonQuery();
    }

    private static List<AuditRow> ReadAudit(IDbCommand cmd)
    {
        cmd.CommandText = "SELECT \"ObjectType\", \"ObjectName\", \"ActionType\", \"Detail\" FROM \"SchemaSmith\".\"ChangeAudit\" WHERE \"SessionId\" = pg_backend_pid() ORDER BY \"Id\"";
        using var reader = cmd.ExecuteReader();
        var rows = new List<AuditRow>();
        while (reader.Read())
            rows.Add(new AuditRow(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
        return rows;
    }
}
