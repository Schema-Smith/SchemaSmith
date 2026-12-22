// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.IO;
using NUnit.Framework;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MySQL;

/// <summary>
/// A changed index a foreign key uses, or a changed unique index, is replaced by the indexes step in one statement. The
/// modified-tables step names it for that step; a deploy that stopped between the two and was resumed began a new session
/// without that list, so the resumed run reported success with the old index in place (#871).
/// </summary>
[NonParallelizable]
public abstract class DeferredIndexSwapResumeTestBase : ObjectScriptDeployFixture
{
    private const string Parent = "dsr_parent", Child = "dsr_child", Index = "ix_dsr_child_pid", Uniq = "dsr_uniq", UniqueKey = "ux_dsr_uniq";
    private const string Folders = """{ "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""";
    private string _checkpointDir = "";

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
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Child}`, `{MainDb}`.`{Parent}`, `{MainDb}`.`{Uniq}`");
        if (Directory.Exists(_checkpointDir)) Directory.Delete(_checkpointDir, true);
    }

    private void WriteTables(string indexColumns, string uniqueColumns)
    {
        WriteFile("Tables", Parent + ".json", $$"""
            { "Name": "{{Parent}}", "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
            """);
        WriteFile("Tables", Child + ".json", $$"""
            { "Name": "{{Child}}", "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "pid", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" }, { "Name": "{{Index}}", "IndexColumns": "{{indexColumns}}" } ],
              "ForeignKeys": [ { "Name": "fk_dsr_child_parent", "Columns": "pid", "RelatedTable": "{{Parent}}", "RelatedColumns": "id" } ] }
            """);
        WriteFile("Tables", Uniq + ".json", $$"""
            { "Name": "{{Uniq}}", "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "a", "DataType": "INT", "Nullable": false },
                { "Name": "b", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" }, { "Name": "{{UniqueKey}}", "Unique": true, "IndexColumns": "{{uniqueColumns}}" } ] }
            """);
    }

    private string Columns(string table, string index) =>
        Scalar($"SELECT GROUP_CONCAT(COLUMN_NAME ORDER BY SEQ_IN_INDEX) FROM INFORMATION_SCHEMA.STATISTICS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{table}' AND INDEX_NAME = '{index}'")?.ToString();

    private long Pending() => Convert.ToInt64(Scalar($"SELECT COUNT(*) FROM `{MainDb}`.SchemaSmith_PendingIndexSwaps WHERE TableName LIKE '%{Uniq}%'"));

    [Test]
    public void ARefusedReplace_StaysPending_AndTheResumedDeployReplacesTheIndexOnceTheRowsFit()
    {
        WritePackage(Folders, "Between");
        WriteTables("pid", "a");
        Deploy();
        Exec($"INSERT INTO `{MainDb}`.`{Uniq}` (id, a, b) VALUES (1, 1, 7), (2, 2, 7)");

        WriteTables("pid", "b");
        var refused = Deploy(expectSuccess: false, checkpointDir: _checkpointDir);
        Assert.Multiple(() =>
        {
            Assert.That(refused.Failure, Is.Not.Null, "two rows share b: " + string.Join(" | ", refused.Log));
            Assert.That(Columns(Uniq, UniqueKey), Is.EqualTo("a"), "the old index stays");
            Assert.That(Pending(), Is.EqualTo(1), "the refused replace is still owed");
        });

        Exec($"UPDATE `{MainDb}`.`{Uniq}` SET b = 8 WHERE id = 2");
        Deploy(checkpointDir: _checkpointDir, resume: true);

        Assert.Multiple(() =>
        {
            Assert.That(Columns(Uniq, UniqueKey), Is.EqualTo("b"), "the resumed run replaced the index as declared");
            Assert.That(Pending(), Is.Zero);
        });
    }

    [Test]
    public void AResumedDeploy_ReplacesTheIndexesTheStoppedRunLeftForTheIndexesStep()
    {
        WritePackage(Folders, "Between");
        WriteTables("pid", "a");
        Deploy();

        WriteTables("pid, id", "b");
        WriteFile("Between", "stop.sql", "SELECT * FROM dsr_no_such_table;");
        var stopped = Deploy(expectSuccess: false, checkpointDir: _checkpointDir);
        Assert.That(stopped.Failure, Is.Not.Null, "the between script stops the first run: " + string.Join(" | ", stopped.Log));
        Assert.That(Columns(Child, Index), Is.EqualTo("pid"), "the stopped run left the index for the indexes step");

        WriteFile("Between", "stop.sql", "SELECT 1;");
        Deploy(checkpointDir: _checkpointDir, resume: true);

        Assert.Multiple(() =>
        {
            Assert.That(Columns(Child, Index), Is.EqualTo("pid,id"), "the index a foreign key uses, as declared");
            Assert.That(Columns(Uniq, UniqueKey), Is.EqualTo("b"), "the unique index, as declared");
        });
    }
}
