// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.PostgreSQL;

/// <summary>
/// A changed unique key is dropped and built in the keys step's transaction, and a changed foreign key in the foreign key
/// step's, so a refusal keeps the old one. The modified-tables step records the unique keys it leaves for the keys step
/// in a table, so a deploy resumed between the two still replaces them.
/// </summary>
[Category("PostgreSQL")]
[Category("Integration")]
[NonParallelizable]
public class UniqueKeySwapTests : ObjectScriptDeployFixture
{
    private const string Parent = "uks_parent", Child = "uks_child", Uniq = "uks_uniq", Excl = "uks_excl";
    private const string ParentKey = "uq_uks_parent_code", ForeignKey = "fk_uks_child_parent", UniqueIndex = "ux_uks_uniq";
    private const string Outside = "uks_outside", OutsideKey = "fk_uks_outside_parent";
    private const string Folders = """{ "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""";
    private string _checkpointDir = "";

    protected override Platform Platform => Platform.PostgreSQL;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("postgres");
    protected override string ConfigPrefix => "PostgreSQL";
    protected override string ProductName => "UniqueKeySwapProduct";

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
        Exec($"DROP TABLE IF EXISTS public.{Outside}, public.{Child}, public.{Parent}, public.{Uniq}, public.{Excl}");
        Exec("""DELETE FROM "SchemaSmith"."PendingIndexSwaps" WHERE "TableName" LIKE 'uks\_%'""");
        if (Directory.Exists(_checkpointDir)) Directory.Delete(_checkpointDir, true);
    }

    private void WriteTables(string parentInclude, string deleteAction, string uniqueColumns, string uniqPrimaryKey = "id")
    {
        WriteFile("Tables", Parent + ".json", $$"""
            { "Name": "{{Parent}}",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "code", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "{{Parent}}_pkey", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" },
                           { "Name": "{{ParentKey}}", "UniqueConstraint": true, "Unique": true, "IndexColumns": "code", "IncludeColumns": "{{parentInclude}}" } ] }
            """);
        WriteFile("Tables", Child + ".json", $$"""
            { "Name": "{{Child}}",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "pcode", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "{{Child}}_pkey", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "ForeignKeys": [ { "Name": "{{ForeignKey}}", "Columns": "pcode", "RelatedTable": "{{Parent}}", "RelatedColumns": "code", "DeleteAction": "{{deleteAction}}" } ] }
            """);
        WriteFile("Tables", Uniq + ".json", $$"""
            { "Name": "{{Uniq}}",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "a", "DataType": "INT", "Nullable": false },
                           { "Name": "b", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "{{Uniq}}_pkey", "PrimaryKey": true, "Unique": true, "IndexColumns": "{{uniqPrimaryKey}}" },
                           { "Name": "{{UniqueIndex}}", "Unique": true, "IndexColumns": "{{uniqueColumns}}" } ] }
            """);
    }

    private void ADeployWithRows()
    {
        WritePackage(Folders, "Between");
        WriteTables("", "", "a");
        Deploy();
        Exec($"INSERT INTO public.{Parent} (id, code) VALUES (1, 10), (2, 20)");
        Exec($"INSERT INTO public.{Child} (id, pcode) VALUES (1, 10)");
        Exec($"INSERT INTO public.{Uniq} (id, a, b) VALUES (1, 1, 1), (2, 2, 2)");
    }

    private string IndexDefinition(string index) =>
        Scalar($"SELECT pg_get_indexdef(to_regclass('public.{index}'))")?.ToString() ?? "";

    private string DeleteAction() =>
        Scalar($"SELECT confdeltype::text FROM pg_constraint WHERE conrelid = 'public.{Child}'::regclass AND conname = '{ForeignKey}'")?.ToString() ?? "";

    private long Pending() => Count("""SELECT COUNT(*) FROM "SchemaSmith"."PendingIndexSwaps" WHERE "TableName" LIKE 'uks\_%'""");

    [Test]
    public void AChangedUniqueConstraintAForeignKeyUses_IsReplaced_AndTheForeignKeyPutBack()
    {
        ADeployWithRows();

        WriteTables("id", "", "a");
        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(IndexDefinition(ParentKey), Does.Contain("INCLUDE (id)"), "the unique constraint, as declared");
            Assert.That(DeleteAction(), Is.EqualTo("a"), "the foreign key on it is back");
            Assert.That(run.Log, Has.Some.Contains("Replacing constraint public.uks_parent.uq_uks_parent_code in one transaction"), string.Join("\n", run.Log));
            Assert.That(Pending(), Is.Zero, "nothing left pending");
        });
    }

    [Test]
    public void AResumedDeploy_ReplacesTheUniqueKeyTheStoppedRunLeftForTheKeysStep()
    {
        ADeployWithRows();

        WriteTables("", "", "b");
        WriteFile("Between", "stop.sql", "SELECT * FROM uks_no_such_table;");
        var stopped = Deploy(expectSuccess: false, checkpointDir: _checkpointDir);
        Assert.That(stopped.Failure, Is.Not.Null, "the between script stops the first run: " + string.Join(" | ", stopped.Log));
        Assert.That(IndexDefinition(UniqueIndex), Does.Contain("(a)"), "the stopped run left the unique index for the keys step");
        Assert.That(Pending(), Is.EqualTo(1), "and recorded it");

        WriteFile("Between", "stop.sql", "SELECT 1;");
        Deploy(checkpointDir: _checkpointDir, resume: true);

        Assert.Multiple(() =>
        {
            Assert.That(IndexDefinition(UniqueIndex), Does.Contain("(b)"), "the unique index, as declared");
            Assert.That(Pending(), Is.Zero, "nothing left pending");
        });
    }

    [Test]
    public void ThePreview_ShowsTheReplaces_ChangesNothing_AndLeavesNothingPending()
    {
        ADeployWithRows();

        WriteTables("", "CASCADE", "b");
        var run = Deploy(whatIf: true);

        Assert.Multiple(() =>
        {
            Assert.That(run.Log, Has.Some.Contains("DROP INDEX \"public\".\"ux_uks_uniq\" CASCADE"), string.Join("\n", run.Log));
            Assert.That(run.Log, Has.Some.Contains("CREATE UNIQUE INDEX \"ux_uks_uniq\""), "and the build after it");
            Assert.That(run.Log, Has.Some.Contains("DROP CONSTRAINT \"fk_uks_child_parent\";"), "the foreign key's drop");
            Assert.That(run.Log, Has.Some.Contains("ADD CONSTRAINT \"fk_uks_child_parent\""), string.Join("\n", run.Log));
            Assert.That(IndexDefinition(UniqueIndex), Does.Contain("(a)"), "the preview changed nothing");
            Assert.That(DeleteAction(), Is.EqualTo("a"), "the preview left the foreign key");
            Assert.That(Pending(), Is.Zero, "nothing left pending");
        });
    }

    // An index-only template drops and builds the changed index in one procedure, which is one transaction.
    private void AnIndexOnlyTemplateWithRows(int secondB)
    {
        WritePackage(Folders, "Between");
        WriteTables("", "", "a");
        Deploy();
        Exec($"INSERT INTO public.{Uniq} (id, a, b) VALUES (1, 1, 7), (2, 2, {secondB})");
        WritePackageWith(", \"IndexOnlyTableQuenches\": true", Folders, "Between");
        WriteTables("", "", "b");
    }

    [Test]
    public void AnIndexOnlyTemplate_AChangedUniqueKeyTheRowsBreak_KeepsTheOldKey()
    {
        AnIndexOnlyTemplateWithRows(7);

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "two rows share b: " + string.Join(" | ", run.Log));
            Assert.That(IndexDefinition(UniqueIndex), Does.Contain("(a)"), "the old key stays as it was");
        });
    }

    [Test]
    public void AnIndexOnlyTemplate_AChangedUniqueKeyTheRowsFit_IsReplaced()
    {
        AnIndexOnlyTemplateWithRows(8);

        Deploy();

        Assert.That(IndexDefinition(UniqueIndex), Does.Contain("(b)"), "the key as declared");
    }

    private void WriteExclusion(string filter) =>
        WriteFile("Tables", Excl + ".json", $$"""
            { "Name": "{{Excl}}",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "code", "DataType": "INT", "Nullable": false },
                           { "Name": "active", "DataType": "BOOLEAN", "Nullable": false } ],
              "Indexes": [ { "Name": "{{Excl}}_pkey", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "ExcludeConstraints": [ { "Name": "ex_uks_excl", "AccessMethod": "btree", "ExcludeColumns": [ { "Column": "code", "Operator": "=" } ], "FilterExpression": "{{filter}}" } ] }
            """);

    private string ExclusionDefinition() =>
        Scalar($"SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conrelid = 'public.{Excl}'::regclass AND conname = 'ex_uks_excl'")?.ToString() ?? "";

    private void AnExclusionWithRows(int secondCode)
    {
        WritePackage(Folders, "Between");
        WriteExclusion("active");
        Deploy();
        Exec($"INSERT INTO public.{Excl} (id, code, active) VALUES (1, 5, false), (2, {secondCode}, false)");
        WriteExclusion("");
    }

    [Test]
    public void AChangedExclusionConstraintTheRowsBreak_KeepsTheOldOne()
    {
        AnExclusionWithRows(5);

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "two rows share code 5: " + string.Join(" | ", run.Log));
            Assert.That(ExclusionDefinition(), Does.Contain("WHERE (active)"), "the old constraint stays as it was");
            Assert.That(Pending(), Is.EqualTo(1), "and stays recorded for the next run");
        });
    }

    [Test]
    public void AChangedExclusionConstraintTheRowsFit_IsReplaced()
    {
        AnExclusionWithRows(6);

        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(ExclusionDefinition(), Does.Not.Contain("WHERE"), "the constraint as declared: " + ExclusionDefinition());
            Assert.That(run.Log, Has.Some.Contains("Replacing constraint public.uks_excl.ex_uks_excl in one transaction"), string.Join("\n", run.Log));
            Assert.That(Pending(), Is.Zero, "nothing left pending");
        });
    }

    // OnlineApply: the declared index is built CONCURRENTLY under a scratch name after the keys step and swapped in.
    private static readonly System.Collections.Generic.Dictionary<string, string> Online = new() { ["OnlineApply"] = "Prefer" };

    private long ScratchIndexes() => Count("SELECT COUNT(*) FROM pg_class WHERE relkind = 'i' AND relname LIKE 'ss\\_swap\\_%'");

    [Test]
    public void Online_AChangedUniqueIndexTheRowsBreak_KeepsTheOldOne_AndLeavesNoScratchIndex()
    {
        ADeployWithRows();
        Exec($"UPDATE public.{Uniq} SET b = 7");

        WriteTables("", "", "b");
        var run = Deploy(expectSuccess: false, settings: Online);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "two rows share b: " + string.Join(" | ", run.Log));
            Assert.That(IndexDefinition(UniqueIndex), Does.Contain("(a)"), "the old index stays as it was");
            Assert.That(ScratchIndexes(), Is.Zero, "the failed build's index is gone");
        });
    }

    [Test]
    public void Online_AChangedUniqueIndexTheRowsFit_IsSwappedIn()
    {
        ADeployWithRows();

        WriteTables("", "", "b");
        var run = Deploy(settings: Online);

        Assert.Multiple(() =>
        {
            Assert.That(IndexDefinition(UniqueIndex), Does.Contain("CREATE UNIQUE INDEX ux_uks_uniq ON public.uks_uniq USING btree (b)"), "the declared index under its name");
            Assert.That(run.Audit, Has.Some.Matches<ChangeAuditRow>(r => r.ObjectName == "public.uks_uniq.ux_uks_uniq" && r.Action == "created" && r.Mode == "online"), "built online");
            Assert.That(ScratchIndexes(), Is.Zero, "no scratch index left");
            Assert.That(Pending(), Is.Zero, "nothing left pending");
            Assert.That(Deploy(settings: Online).Audit, Has.None.Matches<ChangeAuditRow>(r => r.ObjectType is "index" or "constraint"), "and the next deploy changes nothing");
        });
    }

    [Test]
    public void Online_AChangedUniqueConstraintAForeignKeyUses_IsSwappedIn_AndTheForeignKeyPutBack()
    {
        ADeployWithRows();

        WriteTables("id", "", "a");
        Deploy(settings: Online);

        Assert.Multiple(() =>
        {
            Assert.That(IndexDefinition(ParentKey), Does.Contain("INCLUDE (id)"), "the unique constraint, as declared, under its name");
            Assert.That(Count($"SELECT COUNT(*) FROM pg_constraint WHERE conrelid = 'public.{Parent}'::regclass AND conname = '{ParentKey}' AND contype = 'u'"), Is.EqualTo(1), "as a constraint");
            Assert.That(DeleteAction(), Is.EqualTo("a"), "the foreign key on it is back");
            Assert.That(ScratchIndexes(), Is.Zero, "no scratch index left");
        });
    }

    private bool OrphanRefused()
    {
        try { Exec($"INSERT INTO public.{Child} (id, pcode) VALUES (99, 99)"); return false; }
        catch (Npgsql.PostgresException e) when (e.SqlState == "23503") { return true; }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AReplacedKey_AFailureBeforeTheForeignKeyStep_LeavesTheForeignKeyOnIt(bool online)
    {
        WritePackage(Folders + """, { "FolderPath": "After", "QuenchSlot": "AfterTablesScripts" }""", "Between", "After");
        WriteTables("", "", "a");
        Deploy(settings: online ? Online : null);
        Exec($"INSERT INTO public.{Parent} (id, code) VALUES (1, 10)");
        Exec($"INSERT INTO public.{Child} (id, pcode) VALUES (1, 10)");

        WriteTables("id", "", "a");
        WriteFile("After", "stop.sql", "SELECT * FROM uks_no_such_table;");
        var run = Deploy(expectSuccess: false, settings: online ? Online : null);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "the after-tables script stops the run: " + string.Join(" | ", run.Log));
            Assert.That(IndexDefinition(ParentKey), Does.Contain("INCLUDE (id)"), "the unique constraint was replaced");
            Assert.That(DeleteAction(), Is.EqualTo("a"), "the foreign key on it is in force");
            Assert.That(OrphanRefused(), Is.True, "and refuses an orphan");
            Assert.That(Scalar($"SELECT convalidated FROM pg_constraint WHERE conname = '{ForeignKey}'"), Is.True, "validated, as it was");
        });
    }

    private void WriteMovingKey(string keyColumn)
    {
        WriteFile("Tables", Parent + ".json", $$"""
            { "Name": "{{Parent}}",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "code", "DataType": "INT", "Nullable": false },
                           { "Name": "alt", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "{{Parent}}_pkey", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" },
                           { "Name": "{{ParentKey}}", "UniqueConstraint": true, "Unique": true, "IndexColumns": "{{keyColumn}}" } ] }
            """);
        WriteFile("Tables", Child + ".json", $$"""
            { "Name": "{{Child}}",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "pcode", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "{{Child}}_pkey", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "ForeignKeys": [ { "Name": "{{ForeignKey}}", "Columns": "pcode", "RelatedTable": "{{Parent}}", "RelatedColumns": "{{keyColumn}}" } ] }
            """);
    }

    [Test]
    public void AKeyMovedToOtherColumns_WithItsForeignKey_IsReplaced()
    {
        WritePackage(Folders, "Between");
        WriteMovingKey("code");
        Deploy();
        Exec($"INSERT INTO public.{Parent} (id, code, alt) VALUES (1, 10, 100)");
        Exec($"INSERT INTO public.{Child} (id, pcode) VALUES (1, 10)");

        Exec($"UPDATE public.{Parent} SET alt = 10");
        WriteMovingKey("alt");
        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(IndexDefinition(ParentKey), Does.Contain("(alt)"), "the unique constraint, on its new column");
            Assert.That(Scalar($"SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname = '{ForeignKey}'")?.ToString(),
                        Does.Contain("REFERENCES uks_parent(alt)"), "and the foreign key with it");
        });
    }

    [Test]
    public void ARefusedReplace_StaysPending_AndTheResumedDeployReplacesTheKeyOnceTheRowsFit()
    {
        WritePackage(Folders, "Between");
        WriteMovingKey("code");
        Deploy();
        Exec($"INSERT INTO public.{Parent} (id, code, alt) VALUES (1, 10, 100), (2, 20, 100)");
        Exec($"INSERT INTO public.{Child} (id, pcode) VALUES (1, 10)");

        WriteMovingKey("alt");
        var refused = Deploy(expectSuccess: false, checkpointDir: _checkpointDir);
        Assert.Multiple(() =>
        {
            Assert.That(refused.Failure, Is.Not.Null, "two rows share alt: " + string.Join(" | ", refused.Log));
            Assert.That(IndexDefinition(ParentKey), Does.Contain("(code)"), "the old key stays");
            Assert.That(Scalar($"SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname = '{ForeignKey}'")?.ToString(),
                        Does.Contain("REFERENCES uks_parent(code)"), "the foreign key on it stays too");
            Assert.That(OrphanRefused(), Is.True, "and refuses an orphan");
            Assert.That(Pending(), Is.EqualTo(1), "the refused replace is still owed");
        });

        Exec($"UPDATE public.{Parent} SET alt = code");
        Deploy(checkpointDir: _checkpointDir, resume: true);

        Assert.Multiple(() =>
        {
            Assert.That(IndexDefinition(ParentKey), Does.Contain("(alt)"), "the resumed run replaced the key as declared");
            Assert.That(Scalar($"SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname = '{ForeignKey}'")?.ToString(),
                        Does.Contain("REFERENCES uks_parent(alt)"), "and the foreign key with it");
            Assert.That(Pending(), Is.Zero);
        });
    }

    [Test]
    public void AKeyAForeignKeyOutsideThePackageReferences_ChangedWhereTheRowsBreakTheNewOne_KeepsTheKeyAndTheForeignKey()
    {
        WritePackage(Folders, "Between");
        WriteMovingKey("code");
        Deploy();
        Exec($"CREATE TABLE public.{Outside} (id INT PRIMARY KEY, pcode INT CONSTRAINT {OutsideKey} REFERENCES public.{Parent} (code))");
        Exec($"INSERT INTO public.{Parent} (id, code, alt) VALUES (1, 10, 100), (2, 20, 100)");
        Exec($"INSERT INTO public.{Outside} (id, pcode) VALUES (1, 10)");

        WriteMovingKey("alt");
        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(IndexDefinition(ParentKey), Does.Contain("(code)"), "the key the outside foreign key needs stays: " + string.Join(" | ", run.Log));
            Assert.That(Scalar($"SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname = '{OutsideKey}'")?.ToString(),
                        Does.Contain("REFERENCES uks_parent(code)"), "the foreign key outside the package is still there");
            Assert.That(OutsideOrphanRefused(), Is.True, "and refuses an orphan");
            Assert.That(run.Log, Has.Some.Contains($"Kept public.{Parent}.{ParentKey} as it is: foreign key public.{Outside}.{OutsideKey} references it"),
                        "the declared change the deploy did not apply is named");
        });
    }

    private bool OutsideOrphanRefused()
    {
        try { Exec($"INSERT INTO public.{Outside} (id, pcode) VALUES (99, 99)"); return false; }
        catch (Npgsql.PostgresException e) when (e.SqlState == "23503") { return true; }
    }

    private string PrimaryKeyDefinition() => IndexDefinition(Uniq + "_pkey");

    private bool DuplicateIdRefused()
    {
        try { Exec($"INSERT INTO public.{Uniq} (id, a, b) VALUES (1, 90, 90)"); return false; }
        catch (Npgsql.PostgresException e) when (e.SqlState == "23505") { return true; }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AChangedPrimaryKeyTheRowsBreak_KeepsTheOldOne(bool online)
    {
        ADeployWithRows();
        Exec($"UPDATE public.{Uniq} SET b = 7");

        WriteTables("", "", "a", "b");
        var run = Deploy(expectSuccess: false, settings: online ? Online : null);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "two rows share b: " + string.Join(" | ", run.Log));
            Assert.That(PrimaryKeyDefinition(), Does.Contain("(id)"), "the old primary key stays as it was");
            Assert.That(DuplicateIdRefused(), Is.True, "and still refuses a duplicate id");
            Assert.That(ScratchIndexes(), Is.Zero, "no scratch index left");
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AChangedPrimaryKeyTheRowsFit_IsReplaced(bool online)
    {
        ADeployWithRows();

        WriteTables("", "", "a", "b");
        Deploy(settings: online ? Online : null);

        Assert.Multiple(() =>
        {
            Assert.That(PrimaryKeyDefinition(), Does.Contain("CREATE UNIQUE INDEX uks_uniq_pkey ON public.uks_uniq USING btree (b)"), "the declared primary key under its name");
            Assert.That(Count($"SELECT COUNT(*) FROM pg_constraint WHERE conrelid = 'public.{Uniq}'::regclass AND contype = 'p'"), Is.EqualTo(1), "as the primary key");
            Assert.That(ScratchIndexes(), Is.Zero, "no scratch index left");
            Assert.That(Pending(), Is.Zero, "nothing left pending");
            Assert.That(Deploy(settings: online ? Online : null).Audit, Has.None.Matches<ChangeAuditRow>(r => r.ObjectType is "index" or "constraint"), "and the next deploy changes nothing");
        });
    }
}
