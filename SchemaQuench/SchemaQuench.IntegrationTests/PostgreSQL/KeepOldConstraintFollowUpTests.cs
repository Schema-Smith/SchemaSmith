// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

/// <summary>
/// A key or check the package changes is replaced by the step that adds the new one, so rows the new one refuses leave
/// the old one in force: for a primary key that frees a column to be nullable, a key on a column changing type, a key
/// carrying the replica identity or the clustering, an index-only template, an online check or foreign key, a primary
/// key declared under another name, and an online swap that stops before it finishes.
/// </summary>
[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class KeepOldConstraintFollowUpTests : ObjectScriptDeployFixture
{
    private const string Folders = """{ "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""";
    private static readonly Dictionary<string, string> Online = new() { ["OnlineApply"] = "Prefer" };
    private string _checkpointDir = "";

    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "KeepOldFollowUpProduct";

    [SetUp]
    public void StartClean()
    {
        DropThem();
        _checkpointDir = Path.Join(Path.GetTempPath(), $"Checkpoint_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_checkpointDir);
    }

    [TearDown]
    public void DropThem()
    {
        Exec("DROP TABLE IF EXISTS public.kof_fk_child, public.kof_fk_parent, public.kof_pk, public.kof_type, public.kof_ri, public.kof_ck, public.kof_pkname, public.kof_uniq");
        Exec("""DELETE FROM "SchemaSmith"."PendingIndexSwaps" WHERE "TableName" LIKE 'kof\_%'""");
        if (Directory.Exists(_checkpointDir)) Directory.Delete(_checkpointDir, true);
    }

    private string IndexDefinition(string index) =>
        Scalar($"SELECT pg_get_indexdef(to_regclass('public.{index}'))")?.ToString() ?? "";

    private string ConstraintDefinition(string table, string name) =>
        Scalar($"SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conrelid = 'public.{table}'::regclass AND conname = '{name}'")?.ToString() ?? "";

    private bool Refused(string sql, string sqlState)
    {
        try { Exec(sql); return false; }
        catch (Npgsql.PostgresException e) when (e.SqlState == sqlState) { return true; }
    }

    private long ScratchObjects() =>
        Count("SELECT (SELECT COUNT(*) FROM pg_class WHERE relkind = 'i' AND relname LIKE 'ss\\_swap%') + (SELECT COUNT(*) FROM pg_constraint WHERE conname LIKE 'ss\\_swap%')");

    private long Pending() => Count("""SELECT COUNT(*) FROM "SchemaSmith"."PendingIndexSwaps" WHERE "TableName" LIKE 'kof\_%'""");

    // A primary key that drops a column the package now makes nullable.
    private void WritePrimaryKeyTable(string keyColumns, bool bNullable) =>
        WriteFile("Tables", "kof_pk.json", $$"""
            { "Name": "kof_pk",
              "Columns": [ { "Name": "a", "DataType": "INT", "Nullable": false }, { "Name": "b", "DataType": "INT", "Nullable": {{(bNullable ? "true" : "false")}} } ],
              "Indexes": [ { "Name": "kof_pk_pkey", "PrimaryKey": true, "Unique": true, "IndexColumns": "{{keyColumns}}" } ] }
            """);

    // red before: the column pass runs DROP NOT NULL on b while the old key (a, b) still stands, and the deploy stops on
    // "column "b" is in a primary key".
    [TestCase(false)]
    [TestCase(true)]
    public void AChangedPrimaryKeyThatFreesAColumnToBeNullable_TheRowsFit_IsReplaced_AndTheColumnNullable(bool online)
    {
        WritePackage(Folders, "Between");
        WritePrimaryKeyTable("a,b", false);
        Deploy();
        Exec("INSERT INTO public.kof_pk (a, b) VALUES (1, 1), (2, 1)");

        WritePrimaryKeyTable("a", true);
        Deploy(settings: online ? Online : null);

        Assert.Multiple(() =>
        {
            Assert.That(IndexDefinition("kof_pk_pkey"), Does.Contain("(a)"), "the declared primary key");
            Assert.That(Refused("INSERT INTO public.kof_pk (a, b) VALUES (1, 5)", "23505"), Is.True, "which refuses a duplicate a");
            Assert.That(Refused("INSERT INTO public.kof_pk (a, b) VALUES (3, NULL)", "23502"), Is.False, "b takes NULL now");
            Assert.That(ScratchObjects(), Is.Zero, "no scratch object left");
        });
    }

    // red before: the deploy stops in the column pass, before the keys step; with the fix it stops on the rows, and the
    // old key and the column's NOT NULL both stay.
    [TestCase(false)]
    [TestCase(true)]
    public void AChangedPrimaryKeyThatFreesAColumnToBeNullable_TheRowsBreak_KeepsTheOldKeyAndTheColumn(bool online)
    {
        WritePackage(Folders, "Between");
        WritePrimaryKeyTable("a,b", false);
        Deploy();
        Exec("INSERT INTO public.kof_pk (a, b) VALUES (1, 1), (1, 2)");

        WritePrimaryKeyTable("a", true);
        var run = Deploy(expectSuccess: false, settings: online ? Online : null);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "two rows share a: " + string.Join(" | ", run.Log));
            Assert.That(run.Log, Has.None.Contains("is in a primary key"), "stopped by the rows, not by the column pass: " + string.Join(" | ", run.Log));
            Assert.That(IndexDefinition("kof_pk_pkey"), Does.Contain("(a, b)"), "the old primary key stays");
            Assert.That(Refused("INSERT INTO public.kof_pk (a, b) VALUES (5, NULL)", "23502"), Is.True, "and b is still NOT NULL");
        });
    }

    // A unique index on a column whose type changes, and whose old predicate does not fit the new type.
    private void WriteTypeTable(string codeType, string filter) =>
        WriteFile("Tables", "kof_type.json", $$"""
            { "Name": "kof_type",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "code", "DataType": "{{codeType}}", "Nullable": false } ],
              "Indexes": [ { "Name": "kof_type_pkey", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" },
                           { "Name": "ux_kof_type_code", "Unique": true, "IndexColumns": "code", "FilterExpression": "{{filter}}" } ] }
            """);

    // red before: the changed index is kept for the keys step, so the column's ALTER TYPE rebuilds it with "code > 0" on
    // text and the deploy stops on "operator does not exist: text > integer", the column still an integer.
    [Test]
    public void AChangedUniqueIndexOnAColumnChangingType_IsReplaced_AndTheColumnChanged()
    {
        WritePackage(Folders, "Between");
        WriteTypeTable("INT", "code > 0");
        Deploy();
        Exec("INSERT INTO public.kof_type (id, code) VALUES (1, 5), (2, 6)");

        WriteTypeTable("TEXT", "code <> ''");
        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Scalar("SELECT format_type(atttypid, atttypmod) FROM pg_attribute WHERE attrelid = 'public.kof_type'::regclass AND attname = 'code'")?.ToString(),
                Is.EqualTo("text"), "the column as declared");
            Assert.That(IndexDefinition("ux_kof_type_code"), Does.Contain("<> ''"), "the index as declared");
            Assert.That(Refused("INSERT INTO public.kof_type (id, code) VALUES (3, '5')", "23505"), Is.True, "and it refuses a duplicate code");
        });
    }

    // A key (unique index, unique constraint, primary key or exclusion constraint) that loses its id column in the deploy
    // that also changes code's type; two rows share code 5.
    private void WriteChangedKeyTable(string kind, bool bNew)
    {
        var type = bNew ? "BIGINT" : "INT";
        var columns = bNew ? "code" : "id,code";
        var indexes = kind switch
        {
            "exclusion" => "",
            "primary key" => $$""" { "Name": "k_kof_type", "PrimaryKey": true, "Unique": true, "IndexColumns": "{{columns}}" } """,
            "unique constraint" => $$""" { "Name": "k_kof_type", "Unique": true, "UniqueConstraint": true, "IndexColumns": "{{columns}}" } """,
            _ => $$""" { "Name": "k_kof_type", "Unique": true, "IndexColumns": "{{columns}}" } """
        };
        var elements = string.Join(", ", columns.Split(',').Select(c => $$"""{ "Column": "{{c}}", "Operator": "=" }"""));
        var excludes = kind == "exclusion" ? $$""" { "Name": "k_kof_type", "AccessMethod": "btree", "ExcludeColumns": [ {{elements}} ] } """ : "";
        WriteFile("Tables", "kof_type.json", $$"""
            { "Name": "kof_type",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "code", "DataType": "{{type}}", "Nullable": false } ],
              "Indexes": [ {{indexes}} ], "ExcludeConstraints": [ {{excludes}} ] }
            """);
    }

    // The old key's drop takes the foreign key on it along (CASCADE). The keys step then fails on another table, so the
    // foreign-key step never runs. red before: the child is left with no foreign key.
    [Test]
    public void AForeignKeyOnAChangedKeyOverAColumnChangingType_StaysInForce_WhenALaterStepFails()
    {
        WritePackage(Folders, "Between");
        WriteReferencedKeyTables("INT", "", "id,k");
        Deploy();
        Exec("INSERT INTO public.kof_type (id, code) VALUES (1, 5), (2, 6)");
        Exec("INSERT INTO public.kof_fk_child (id, pid) VALUES (1, 5)");
        Exec("INSERT INTO public.kof_uniq (id, k) VALUES (1, 7), (2, 7)");

        WriteReferencedKeyTables("BIGINT", """, "IncludeColumns": "id" """, "k");
        var run = Deploy(expectSuccess: false);

        var log = string.Join(" | ", run.Log);
        Assert.Multiple(() =>
        {
            Assert.That(log, Does.Contain("23505:").And.Contain("ux_kof_uniq"), "two rows of the other table share k 7: " + log);
            Assert.That(IndexDefinition("k_kof_type"), Does.Contain("INCLUDE (id)"), "the key as declared: " + log);
            Assert.That(ConstraintDefinition("kof_fk_child", "fk_kof_child"), Does.Contain("REFERENCES kof_type(code)"), log);
            Assert.That(Refused("INSERT INTO public.kof_fk_child (id, pid) VALUES (2, 99)", "23503"), Is.True, "and it still refuses a pid that is no code");
        });
    }

    private void WriteReferencedKeyTables(string type, string extra, string otherKey)
    {
        WriteFile("Tables", "kof_type.json", $$"""
            { "Name": "kof_type",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "code", "DataType": "{{type}}", "Nullable": false } ],
              "Indexes": [ { "Name": "k_kof_type", "Unique": true, "UniqueConstraint": true, "IndexColumns": "code"{{extra}} } ] }
            """);
        WriteFile("Tables", "kof_fk_child.json", """
            { "Name": "kof_fk_child",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "pid", "DataType": "BIGINT", "Nullable": true } ],
              "ForeignKeys": [ { "Name": "fk_kof_child", "Columns": "pid", "RelatedTableSchema": "public", "RelatedTable": "kof_type", "RelatedColumns": "code" } ] }
            """);
        WriteFile("Tables", "kof_uniq.json", $$"""
            { "Name": "kof_uniq",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "k", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "ux_kof_uniq", "Unique": true, "IndexColumns": "{{otherKey}}" } ] }
            """);
    }

    // The generated column reads the changing one, so it is dropped, with its unique index and its check, and added again.
    // Rows that then refuse the index (3.2 and 3.4 round to one number) or the check (1.4 rounds to 1, doubled 2) leave all of it.
    // red before: the table has neither the index or check nor the generated column, and code is already changed.
    [TestCase("3.2", "3.4", "23505", TestName = "AGeneratedColumnReadingAChangingOne_RowsItsUniqueIndexRefuses_StaysWithItsIndexAndCheck")]
    [TestCase("1.4", "3", "23514", TestName = "AGeneratedColumnReadingAChangingOne_RowsItsCheckRefuses_StaysWithItsIndexAndCheck")]
    public void AGeneratedColumnReadingAChangingOne_TheRowsBreak(string first, string second, string sqlState)
    {
        WritePackage(Folders, "Between");
        WriteGeneratedTable("NUMERIC(10,2)");
        Deploy();
        Exec($"INSERT INTO public.kof_type (id, code) VALUES (1, {first}), (2, {second})");

        WriteGeneratedTable("NUMERIC(10,0)");
        var run = Deploy(expectSuccess: false);

        var log = string.Join(" | ", run.Log);
        Assert.Multiple(() =>
        {
            Assert.That(log, Does.Contain(sqlState + ":"), "the rows refuse it: " + log);
            Assert.That(CodeType(), Is.EqualTo("numeric(10,2)"), "the column is not changed: " + log);
            Assert.That(IndexDefinition("k_kof_type"), Does.Contain("(twice)"), "the index stays");
            Assert.That(ConstraintDefinition("kof_type", "ck_kof_twice"), Does.Contain("twice"), "and the check");
        });
    }

    [Test]
    public void AGeneratedColumnReadingAChangingOne_TheRowsFit_IsPutBackWithItsIndexAndCheck()
    {
        WritePackage(Folders, "Between");
        WriteGeneratedTable("NUMERIC(10,2)");
        Deploy();
        Exec("INSERT INTO public.kof_type (id, code) VALUES (1, 2), (2, 3)");

        WriteGeneratedTable("NUMERIC(12,2)");
        var run = Deploy();
        var again = Deploy();

        var log = string.Join(" | ", run.Log);
        Assert.Multiple(() =>
        {
            Assert.That(CodeType(), Is.EqualTo("numeric(12,2)"), log);
            Assert.That(Scalar("SELECT string_agg(twice::text, ',' ORDER BY id) FROM public.kof_type"), Is.EqualTo("4.00,6.00"));
            Assert.That(IndexDefinition("k_kof_type"), Does.Contain("(twice)"), log);
            Assert.That(ConstraintDefinition("kof_type", "ck_kof_twice"), Does.Contain("twice"), log);
            Assert.That(string.Join(" | ", again.Log), Does.Not.Contain("k_kof_type").And.Not.Contain("twice"), "nothing left to do");
        });
    }

    private void WriteGeneratedTable(string type) =>
        WriteFile("Tables", "kof_type.json", $$"""
            { "Name": "kof_type",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "code", "DataType": "{{type}}", "Nullable": false },
                           { "Name": "twice", "DataType": "NUMERIC(12,2)", "Nullable": true, "Generated": "ALWAYS", "GenerationExpression": "code * 2" } ],
              "Indexes": [ { "Name": "k_kof_type", "Unique": true, "IndexColumns": "twice" } ],
              "CheckConstraints": [ { "Name": "ck_kof_twice", "Expression": "twice <> 2 OR id = 0" } ] }
            """);

    private string CodeType() =>
        Scalar("SELECT format_type(atttypid, atttypmod) FROM pg_attribute WHERE attrelid = 'public.kof_type'::regclass AND attname = 'code'")?.ToString();

    // red before: the old key came off with the column's type change, and the rows refuse the new one in a later
    // transaction, so the table is left with neither.
    [TestCase("unique index", "")]
    [TestCase("unique constraint", "")]
    [TestCase("primary key", "")]
    [TestCase("exclusion", "")]
    [TestCase("unique index", "Prefer")]
    [TestCase("primary key", "Prefer")]
    public void AChangedKeyOnAColumnChangingType_TheRowsBreak_KeepsTheOldKeyAndTheColumn(string kind, string online)
    {
        WritePackage(Folders, "Between");
        WriteChangedKeyTable(kind, bNew: false);
        Deploy();
        Exec("INSERT INTO public.kof_type (id, code) VALUES (1, 5), (2, 5)");

        WriteChangedKeyTable(kind, bNew: true);
        var run = Deploy(expectSuccess: false, settings: online == "" ? null : Online);

        var log = string.Join(" | ", run.Log);
        Assert.Multiple(() =>
        {
            Assert.That(log, Does.Contain(kind == "exclusion" ? "23P01:" : "23505:"), "two rows share code 5: " + log);
            Assert.That(IndexDefinition("k_kof_type"), Does.Contain("(id, code)"), "the old key stays: " + log);
            Assert.That(CodeType(), Is.EqualTo("integer"), "and the column is not changed");
        });
    }

    [TestCase("unique index", "")]
    [TestCase("unique constraint", "")]
    [TestCase("primary key", "")]
    [TestCase("exclusion", "")]
    [TestCase("unique index", "Prefer")]
    public void AChangedKeyOnAColumnChangingType_TheRowsFit_IsMade(string kind, string online)
    {
        WritePackage(Folders, "Between");
        WriteChangedKeyTable(kind, bNew: false);
        Deploy();
        Exec("INSERT INTO public.kof_type (id, code) VALUES (1, 5), (2, 6)");

        WriteChangedKeyTable(kind, bNew: true);
        var run = Deploy(settings: online == "" ? null : Online);

        Assert.Multiple(() =>
        {
            Assert.That(IndexDefinition("k_kof_type"), Does.Contain("(code)"), string.Join(" | ", run.Log));
            Assert.That(CodeType(), Is.EqualTo("bigint"));
            Assert.That(ScratchObjects(), Is.Zero, "nothing left under a scratch name");
        });
    }

    // A unique index that carries the replica identity and the clustering.
    private void WriteReplicaTable(string uniqueColumns) =>
        WriteFile("Tables", "kof_ri.json", $$"""
            { "Name": "kof_ri", "ReplicaIdentity": "Index", "ReplicaIdentityIndex": "ux_kof_ri",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "a", "DataType": "INT", "Nullable": false },
                           { "Name": "b", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "kof_ri_pkey", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" },
                           { "Name": "ux_kof_ri", "Unique": true, "Clustered": true, "IndexColumns": "{{uniqueColumns}}" } ] }
            """);

    // red before: online, the follow-up drops the old index after the replica identity and clustering steps have run, so
    // the table is left with no index carrying the identity (in effect REPLICA IDENTITY NOTHING) and no clustering; in
    // one transaction the clustering is lost the same way.
    [TestCase(false)]
    [TestCase(true)]
    public void AChangedUniqueIndexCarryingTheReplicaIdentityAndClustering_KeepsBothOnTheNewOne(bool online)
    {
        WritePackage(Folders, "Between");
        WriteReplicaTable("a");
        Deploy();
        Exec("INSERT INTO public.kof_ri (id, a, b) VALUES (1, 1, 1), (2, 2, 2)");

        WriteReplicaTable("b");
        Deploy(settings: online ? Online : null);

        Assert.Multiple(() =>
        {
            Assert.That(IndexDefinition("ux_kof_ri"), Does.Contain("(b)"), "the declared index");
            Assert.That(Scalar("SELECT relreplident::text FROM pg_class WHERE oid = 'public.kof_ri'::regclass")?.ToString(), Is.EqualTo("i"), "identity by index");
            Assert.That(Scalar("SELECT ic.relname FROM pg_index ix JOIN pg_class ic ON ic.oid = ix.indexrelid WHERE ix.indrelid = 'public.kof_ri'::regclass AND ix.indisreplident")?.ToString(),
                Is.EqualTo("ux_kof_ri"), "carried by the new index");
            Assert.That(Scalar("SELECT indisclustered FROM pg_index WHERE indexrelid = to_regclass('public.ux_kof_ri')"), Is.EqualTo(true), "which the table is clustered on");
            Assert.That(ScratchObjects(), Is.Zero, "no scratch object left");
        });
    }

    private void WriteUniqueTable(string uniqueColumns) =>
        WriteFile("Tables", "kof_uniq.json", $$"""
            { "Name": "kof_uniq",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "a", "DataType": "INT", "Nullable": false },
                           { "Name": "b", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "kof_uniq_pkey", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" },
                           { "Name": "ux_kof_uniq", "Unique": true, "IndexColumns": "{{uniqueColumns}}" } ] }
            """);

    private void AnIndexOnlyTemplateWithRows(int secondB)
    {
        WritePackage(Folders, "Between");
        WriteUniqueTable("a");
        Deploy();
        Exec($"INSERT INTO public.kof_uniq (id, a, b) VALUES (1, 1, 7), (2, 2, {secondB})");
        WritePackageWith(", \"IndexOnlyTableQuenches\": true", Folders, "Between");
        WriteUniqueTable("b");
    }

    // red before: online, the index-only step drops the old index in its own transaction and queues the build, which the
    // rows refuse: the table is left with no unique index at all.
    [Test]
    public void Online_AnIndexOnlyTemplate_AChangedUniqueIndexTheRowsBreak_KeepsTheOldOne()
    {
        AnIndexOnlyTemplateWithRows(7);

        var run = Deploy(expectSuccess: false, settings: Online);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "two rows share b: " + string.Join(" | ", run.Log));
            Assert.That(IndexDefinition("ux_kof_uniq"), Does.Contain("(a)"), "the old index stays as it was");
            Assert.That(Refused("INSERT INTO public.kof_uniq (id, a, b) VALUES (9, 1, 99)", "23505"), Is.True, "and still refuses a duplicate a");
            Assert.That(ScratchObjects(), Is.Zero, "the failed build's index is gone");
        });
    }

    // red before: passes too (dropped, then built); kept so the swap path is proven to finish.
    [Test]
    public void Online_AnIndexOnlyTemplate_AChangedUniqueIndexTheRowsFit_IsSwappedIn()
    {
        AnIndexOnlyTemplateWithRows(8);

        var run = Deploy(settings: Online);

        Assert.Multiple(() =>
        {
            Assert.That(IndexDefinition("ux_kof_uniq"), Does.Contain("CREATE UNIQUE INDEX ux_kof_uniq ON public.kof_uniq USING btree (b)"), "the declared index under its name");
            Assert.That(run.Audit, Has.Some.Matches<ChangeAuditRow>(r => r.ObjectName == "public.kof_uniq.ux_kof_uniq" && r.Action == "created" && r.Mode == "online"), "built online");
            Assert.That(ScratchObjects(), Is.Zero, "no scratch index left");
        });
    }

    private void WriteCheckTable(string expression) =>
        WriteFile("Tables", "kof_ck.json", $$"""
            { "Name": "kof_ck",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "a", "DataType": "INT", "Nullable": false },
                           { "Name": "b", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "kof_ck_pkey", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "CheckConstraints": [ { "Name": "ck_kof_ck", "Expression": "{{expression}}" } ] }
            """);

    // red before: the old check is dropped and the new one added NOT VALID in the keys step; the deferred validation the
    // rows refuse leaves CHECK ((b > 0)) NOT VALID in force, and a row with a = -1 goes in.
    [Test]
    public void Online_AChangedCheckTheRowsBreak_KeepsTheOldCheckInForce()
    {
        WritePackage(Folders, "Between");
        WriteCheckTable("a > 0");
        Deploy();
        Exec("INSERT INTO public.kof_ck (id, a, b) VALUES (1, 1, 0)");

        WriteCheckTable("b > 0");
        var run = Deploy(expectSuccess: false, settings: Online);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "a stored row has b = 0: " + string.Join(" | ", run.Log));
            Assert.That(ConstraintDefinition("kof_ck", "ck_kof_ck"), Is.EqualTo("CHECK ((a > 0))"), "the old check stays");
            Assert.That(Refused("INSERT INTO public.kof_ck (id, a, b) VALUES (2, -1, 5)", "23514"), Is.True, "and still refuses a = -1");
            Assert.That(ScratchObjects(), Is.Zero, "no scratch check is left");
            Assert.That(Refused("INSERT INTO public.kof_ck (id, a, b) VALUES (3, 5, -1)", "23514"), Is.False, "so a row the old check allows goes in");
        });
    }

    // red before: passes on the check's definition; the scratch-object and next-deploy assertions guard the swap's finish.
    [Test]
    public void Online_AChangedCheckTheRowsFit_IsSwappedIn_Validated()
    {
        WritePackage(Folders, "Between");
        WriteCheckTable("a > 0");
        Deploy();
        Exec("INSERT INTO public.kof_ck (id, a, b) VALUES (1, 1, 1)");

        WriteCheckTable("b > 0");
        Deploy(settings: Online);

        Assert.Multiple(() =>
        {
            Assert.That(ConstraintDefinition("kof_ck", "ck_kof_ck"), Is.EqualTo("CHECK ((b > 0))"), "the declared check, validated, under its name");
            Assert.That(Refused("INSERT INTO public.kof_ck (id, a, b) VALUES (2, 1, 0)", "23514"), Is.True, "in force");
            Assert.That(ScratchObjects(), Is.Zero, "no scratch check left");
            Assert.That(Deploy(settings: Online).Audit, Has.None.Matches<ChangeAuditRow>(r => r.ObjectType == "constraint"), "and the next deploy changes nothing");
        });
    }

    private void WriteForeignKeyTables(string relatedColumn, string type = "INT")
    {
        WriteFile("Tables", "kof_fk_parent.json", $$"""
            { "Name": "kof_fk_parent",
              "Columns": [ { "Name": "id", "DataType": "{{type}}", "Nullable": false }, { "Name": "k", "DataType": "{{type}}", "Nullable": false } ],
              "Indexes": [ { "Name": "kof_fk_parent_pkey", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" },
                           { "Name": "uq_kof_fk_parent_k", "UniqueConstraint": true, "Unique": true, "IndexColumns": "k" } ] }
            """);
        WriteFile("Tables", "kof_fk_child.json", $$"""
            { "Name": "kof_fk_child",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "pid", "DataType": "{{type}}", "Nullable": true } ],
              "Indexes": [ { "Name": "kof_fk_child_pkey", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "ForeignKeys": [ { "Name": "fk_kof_fk_child", "Columns": "pid", "RelatedTable": "kof_fk_parent", "RelatedColumns": "{{relatedColumn}}" } ] }
            """);
    }

    // red before: the old key is dropped and the new one added NOT VALID; the deferred validation the rows refuse leaves
    // the new key, and a child pointing at a k that is no id goes in.
    [Test]
    public void Online_AChangedForeignKeyTheRowsBreak_KeepsTheOldKeyInForce()
    {
        WritePackage(Folders, "Between");
        WriteForeignKeyTables("id");
        Deploy();
        Exec("INSERT INTO public.kof_fk_parent (id, k) VALUES (1, 100)");
        Exec("INSERT INTO public.kof_fk_child (id, pid) VALUES (1, 1)");

        WriteForeignKeyTables("k");
        var run = Deploy(expectSuccess: false, settings: Online);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "the child's pid 1 is no k: " + string.Join(" | ", run.Log));
            Assert.That(ConstraintDefinition("kof_fk_child", "fk_kof_fk_child"), Does.Contain("REFERENCES kof_fk_parent(id)"), "the old key stays");
            Assert.That(Refused("INSERT INTO public.kof_fk_child (id, pid) VALUES (2, 100)", "23503"), Is.True, "and still refuses a pid that is no id");
            Assert.That(ScratchObjects(), Is.Zero, "no scratch key is left");
            Assert.That(Refused("INSERT INTO public.kof_fk_child (id, pid) VALUES (3, 1)", "23503"), Is.False, "so a pid the old key allows goes in");
        });
    }

    // red before: passes on the definition; the scratch-object and next-deploy assertions guard the swap's finish.
    [Test]
    public void Online_AChangedForeignKeyTheRowsFit_IsSwappedIn_Validated()
    {
        WritePackage(Folders, "Between");
        WriteForeignKeyTables("id");
        Deploy();
        Exec("INSERT INTO public.kof_fk_parent (id, k) VALUES (1, 1)");
        Exec("INSERT INTO public.kof_fk_child (id, pid) VALUES (1, 1)");

        WriteForeignKeyTables("k");
        Deploy(settings: Online);

        Assert.Multiple(() =>
        {
            Assert.That(ConstraintDefinition("kof_fk_child", "fk_kof_fk_child"), Does.Contain("REFERENCES kof_fk_parent(k)").And.Not.Contain("NOT VALID"), "the declared key, validated, under its name");
            Assert.That(ScratchObjects(), Is.Zero, "no scratch key left");
            Assert.That(Deploy(settings: Online).Audit, Has.None.Matches<ChangeAuditRow>(r => r.ObjectType == "foreignKey"), "and the next deploy changes nothing");
        });
    }

    private void WritePrimaryKeyNameTable(string keyName, string keyColumn) =>
        WriteFile("Tables", "kof_pkname.json", $$"""
            { "Name": "kof_pkname",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "code", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "{{keyName}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "{{keyColumn}}" } ] }
            """);

    private long PrimaryKeys() => Count("SELECT COUNT(*) FROM pg_constraint WHERE conrelid = 'public.kof_pkname'::regclass AND contype = 'p'");

    // red before: the old primary key, no longer declared by name, is dropped in the table pass; the keys step's add fails
    // on the rows, and the table is left with no primary key, taking a duplicate id.
    [TestCase(false)]
    [TestCase(true)]
    public void APrimaryKeyDeclaredUnderAnotherName_TheRowsBreak_KeepsTheOldOne(bool online)
    {
        WritePackage(Folders, "Between");
        WritePrimaryKeyNameTable("kof_pkname_pkey", "id");
        Deploy(dropUnknownIndexes: true);
        Exec("INSERT INTO public.kof_pkname (id, code) VALUES (1, 5), (2, 5)");

        WritePrimaryKeyNameTable("pk_kof_pkname", "code");
        var run = Deploy(expectSuccess: false, settings: online ? Online : null, dropUnknownIndexes: true);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "two rows share code: " + string.Join(" | ", run.Log));
            Assert.That(IndexDefinition("kof_pkname_pkey"), Does.Contain("(id)"), "the old primary key stays");
            Assert.That(PrimaryKeys(), Is.EqualTo(1), "the only one");
            Assert.That(Refused("INSERT INTO public.kof_pkname (id, code) VALUES (1, 9)", "23505"), Is.True, "and still refuses a duplicate id");
            Assert.That(ScratchObjects(), Is.Zero, "no scratch object left");
        });
    }

    // red before: passes (dropped, then added); kept so the replace path is proven to finish with one primary key.
    [TestCase(false)]
    [TestCase(true)]
    public void APrimaryKeyDeclaredUnderAnotherName_TheRowsFit_IsReplaced(bool online)
    {
        WritePackage(Folders, "Between");
        WritePrimaryKeyNameTable("kof_pkname_pkey", "id");
        Deploy(dropUnknownIndexes: true);
        Exec("INSERT INTO public.kof_pkname (id, code) VALUES (1, 5), (2, 6)");

        WritePrimaryKeyNameTable("pk_kof_pkname", "code");
        Deploy(settings: online ? Online : null, dropUnknownIndexes: true);

        Assert.Multiple(() =>
        {
            Assert.That(IndexDefinition("pk_kof_pkname"), Does.Contain("(code)"), "the declared primary key");
            Assert.That(PrimaryKeys(), Is.EqualTo(1), "the only one");
            Assert.That(IndexDefinition("kof_pkname_pkey"), Is.Empty, "the old one is gone");
            Assert.That(Pending(), Is.Zero, "nothing left pending");
        });
    }

    // red before: the keys step deletes the swap's record in its own transaction, before the online build runs; the build
    // the rows refuse leaves nothing recorded, so the resumed deploy finds the old index under the declared name, builds
    // nothing and reports success with the old definition.
    [Test]
    public void Online_ASwapTheRowsStop_StaysRecorded_AndTheResumedDeployReplacesIt()
    {
        WritePackage(Folders, "Between");
        WriteUniqueTable("a");
        Deploy();
        Exec("INSERT INTO public.kof_uniq (id, a, b) VALUES (1, 1, 7), (2, 2, 7)");

        WriteUniqueTable("b");
        var stopped = Deploy(expectSuccess: false, settings: Online, checkpointDir: _checkpointDir);
        Assert.That(stopped.Failure, Is.Not.Null, "two rows share b: " + string.Join(" | ", stopped.Log));
        Assert.That(Pending(), Is.EqualTo(1), "the swap stays recorded");

        Exec("UPDATE public.kof_uniq SET b = 8 WHERE id = 2");
        Deploy(settings: Online, checkpointDir: _checkpointDir, resume: true);

        Assert.Multiple(() =>
        {
            Assert.That(IndexDefinition("ux_kof_uniq"), Does.Contain("(b)"), "the index, as declared");
            Assert.That(Pending(), Is.Zero, "nothing left pending");
            Assert.That(ScratchObjects(), Is.Zero, "no scratch index left");
        });
    }

    private string ChildKeyType() =>
        Scalar("SELECT data_type FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'kof_fk_child' AND column_name = 'pid'")?.ToString() ?? "";

    // red before: the table pass drops a key on a column changing type and ForeignKeyQuench adds the declared one in a
    // later transaction; the rows refuse it, so the table is left with no key and the column already BIGINT.
    [Test]
    public void AChangedForeignKeyOnColumnsChangingType_TheRowsBreak_IsRefusedWithNothingChanged()
    {
        WritePackage(Folders, "Between");
        WriteForeignKeyTables("id");
        Deploy();
        Exec("INSERT INTO public.kof_fk_parent (id, k) VALUES (1, 100)");
        Exec("INSERT INTO public.kof_fk_child (id, pid) VALUES (1, 1)");

        WriteForeignKeyTables("k", "BIGINT");
        var run = Deploy(expectSuccess: false);

        var log = string.Join(" | ", run.Log);
        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "the child's pid 1 is no k: " + log);
            Assert.That(log, Does.Contain("Refused: foreign key public.kof_fk_child.fk_kof_fk_child as declared: 1 row(s) would have no matching row"));
            Assert.That(ConstraintDefinition("kof_fk_child", "fk_kof_fk_child"), Does.Contain("REFERENCES kof_fk_parent(id)"), "the old key stays");
            Assert.That(ChildKeyType(), Is.EqualTo("integer"), "and the column is not changed");
            Assert.That(Refused("INSERT INTO public.kof_fk_child (id, pid) VALUES (2, 100)", "23503"), Is.True, "the old key still refuses a pid that is no id");
        });
    }

    // red before: the preview names nothing about the key.
    [Test]
    public void ThePreview_WarnsOfAChangedForeignKeyOnColumnsChangingTypeTheRowsBreak()
    {
        WritePackage(Folders, "Between");
        WriteForeignKeyTables("id");
        Deploy();
        Exec("INSERT INTO public.kof_fk_parent (id, k) VALUES (1, 100)");
        Exec("INSERT INTO public.kof_fk_child (id, pid) VALUES (1, 1)");

        WriteForeignKeyTables("k", "BIGINT");
        var run = Deploy(whatIf: true);

        Assert.Multiple(() =>
        {
            Assert.That(string.Join(" | ", run.Log), Does.Contain("Would refuse foreign key public.kof_fk_child.fk_kof_fk_child as declared: 1 row(s)"));
            Assert.That(run.WouldFail(), Is.EqualTo("foreignKey public.kof_fk_child.fk_kof_fk_child: 1 row(s) would have no matching row in the referenced table once its columns change type"));
            Assert.That(ConstraintDefinition("kof_fk_child", "fk_kof_fk_child"), Does.Contain("REFERENCES kof_fk_parent(id)"));
            Assert.That(ChildKeyType(), Is.EqualTo("integer"));
        });
    }

    // Guards the check against refusing a change the rows allow.
    [Test]
    public void AChangedForeignKeyOnColumnsChangingType_TheRowsFit_IsMade()
    {
        WritePackage(Folders, "Between");
        WriteForeignKeyTables("id");
        Deploy();
        Exec("INSERT INTO public.kof_fk_parent (id, k) VALUES (1, 100), (100, 1)");
        Exec("INSERT INTO public.kof_fk_child (id, pid) VALUES (1, 100), (2, NULL)");

        WriteForeignKeyTables("k", "BIGINT");
        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(ConstraintDefinition("kof_fk_child", "fk_kof_fk_child"), Does.Contain("REFERENCES kof_fk_parent(k)"), string.Join(" | ", run.Log));
            Assert.That(ChildKeyType(), Is.EqualTo("bigint"));
        });
    }

    // A run stopped before the validation leaves the scratch check (the failed run stands in for a stop); the resumed
    // deploy reuses it when the rows fit and takes it away when they refuse it again.
    [TestCase(false)]
    [TestCase(true)]
    public void Online_ACheckReplaceThatStops_TheResumedDeployLeavesNoScratch(bool rowsFitOnResume)
    {
        WritePackage(Folders, "Between");
        WriteCheckTable("a > 0");
        Deploy();
        Exec("INSERT INTO public.kof_ck (id, a, b) VALUES (1, 1, 0)");

        WriteCheckTable("b > 0");
        var stopped = Deploy(expectSuccess: false, settings: Online, checkpointDir: _checkpointDir);
        Assert.That(stopped.Failure, Is.Not.Null, "a stored row has b = 0: " + string.Join(" | ", stopped.Log));

        if (rowsFitOnResume) Exec("UPDATE public.kof_ck SET b = 1 WHERE id = 1");
        var resumed = Deploy(expectSuccess: rowsFitOnResume, settings: Online, checkpointDir: _checkpointDir, resume: true);

        Assert.Multiple(() =>
        {
            Assert.That(ScratchObjects(), Is.Zero, "no scratch check is left: " + string.Join(" | ", resumed.Log));
            Assert.That(ConstraintDefinition("kof_ck", "ck_kof_ck"), Is.EqualTo(rowsFitOnResume ? "CHECK ((b > 0))" : "CHECK ((a > 0))"));
        });
    }
}
