// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using Schema.Utility;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A row whose match column is NULL is found again (#1112): it stays, once, and is not written when nothing differs, whether or not
/// the column is marked with <c>*</c>.
/// </summary>
[NonParallelizable]
public abstract class NullKeyDeliverySharedTests : ObjectScriptDeployFixture
{
    protected const string Prefix = "nkd_";
    private const string Rows = "[{\"id\":1,\"w\":1,\"x\":1},{\"id\":2,\"w\":2,\"x\":2},{\"id\":null,\"w\":7,\"x\":7}]";

    protected override string ProductName => "NullKeyDeliveryProduct";
    protected virtual string Identity(string name) => $"\"Name\": \"{Prefix}{name}\"";
    protected virtual string Related => $"\"RelatedTable\": \"{Prefix}t\"";
    protected abstract string Table(string name);
    protected abstract string SchemaOrDb { get; }
    protected virtual string DropSql(string name) => $"DROP TABLE IF EXISTS {Table(name)}";

    /// <summary>Has every write to a row of the table whose id is NULL add a row to the log table.</summary>
    protected abstract void LogWritesToTheRowWithoutAKey();

    [SetUp]
    [TearDown]
    public void DropTables()
    {
        foreach (var name in new[] { "kid", "t", "log" }) Exec(DropSql(name));
    }

    protected void WriteTable(string delivery = "", string index = "")
    {
        WriteFile("Tables", "t.json", $$"""
            { {{Identity("t")}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": true }, { "Name": "w", "DataType": "INT", "Nullable": false }, { "Name": "x", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "ux_nkd_w", "Unique": true, "IndexColumns": "w" }{{index}} ]{{delivery}} }
            """);
    }

    // The three rows of the file, and one it does not have.
    protected void DeployTheTable(string index = "")
    {
        WritePackageWith("", """{ "FolderPath": "After Scripts", "QuenchSlot": "After" }""", "After Scripts");
        WriteTable(index: index);
        Deploy();
        Exec($"INSERT INTO {Table("t")} (id, w, x) VALUES (1, 1, 1), (2, 2, 2), (9, 9, 9), (NULL, 7, 7)");
    }

    protected DeployResult Deliver(bool byScript, string mergeType, string key, string rows, string encoding = "Json", bool expectSuccess = true, bool whatIf = false, Func<string, string> edit = null, string index = "")
    {
        if (!byScript)
        {
            WriteTable($", \"DataDelivery\": {{ \"ContentFile\": \"t.tabledata\", \"MergeType\": \"{mergeType}\", \"ContentEncoding\": \"{encoding}\"{(key == null ? "" : $", \"MatchColumns\": \"{key}\"")} }}", index);
            WriteFile("", "t.tabledata", rows);
            return Deploy(expectSuccess: expectSuccess, whatIf: whatIf, deliverData: true);
        }
        using var cmd = Connection.CreateCommand();
        key ??= MergeScriptHelper.GetKeyColumns(Platform, cmd, SchemaOrDb, Prefix + "t");
        var script = MergeScriptHelper.BuildMergeScript(Platform, cmd, SchemaOrDb, Prefix + "t", rows, key,
            mergeUpdate: true, mergeDelete: mergeType.EndsWith("Delete", StringComparison.Ordinal), disableTriggers: false, tokenizeScripts: false, mergeFilter: null,
            pgServerVersionNum: Platform.GetBasePlatform() == Platform.PostgreSQL ? (int)Count("SELECT current_setting('server_version_num')::int / 10000") : 0,
            mySqlServerVersionNum: Platform.GetBasePlatform() == Platform.MySQL ? (int)Count("SELECT SUBSTRING_INDEX(VERSION(), '.', 1) * 100 + SUBSTRING_INDEX(SUBSTRING_INDEX(VERSION(), '.', 2), '.', -1)") : 0);
        WriteFile("After Scripts", "Populate t.sql", edit == null ? script : edit(script));
        return Deploy(expectSuccess: expectSuccess, whatIf: whatIf);
    }

    protected long RowsWithoutAKey(string where = "1 = 1") => Count($"SELECT COUNT(*) FROM {Table("t")} WHERE id IS NULL AND {where}");

    [Test]
    public void ARowWhoseKeyIsNull_StaysOnce_AndIsNotWritten([Values] bool byScript, [Values("Insert/Update", "Insert/Update/Delete")] string mergeType, [Values("id", "*id")] string key)
    {
        DeployTheTable();
        LogWritesToTheRowWithoutAKey();

        Deliver(byScript, mergeType, key, Rows);
        Deploy(deliverData: true);

        Assert.Multiple(() =>
        {
            Assert.That(RowsWithoutAKey("w = 7 AND x = 7"), Is.EqualTo(1), "rows whose key is NULL");
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("log")}"), Is.Zero, "writes to it");
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.EqualTo(mergeType.EndsWith("Delete", StringComparison.Ordinal) ? 3 : 4), "rows in all");
        });
    }

    [Test]
    public void ARowWhoseKeyIsNull_IsUpdatedInPlace([Values] bool byScript)
    {
        DeployTheTable();

        Deliver(byScript, "Insert/Update", "id", Rows.Replace("\"x\":7", "\"x\":8"));

        Assert.That(RowsWithoutAKey("w = 7 AND x = 8"), Is.EqualTo(1));
    }

    // MySQL and MariaDB stored the row once more at each deploy.
    [Test]
    public void ARowWhoseKeyIsNull_IsNotStoredAgain_HoweverOftenItIsDeployed([Values] bool byScript)
    {
        DeployTheTable();

        Deliver(byScript, "Insert/Update", "id", Rows.Replace("\"w\":7,\"x\":7", "\"w\":70,\"x\":70"));
        for (var deploy = 0; deploy < 2; deploy++) Deploy(deliverData: true);

        Assert.That(RowsWithoutAKey("w = 70 AND x = 70"), Is.EqualTo(1));
        Assert.That(RowsWithoutAKey(), Is.EqualTo(1));
    }

    // The tools find the unique index themselves. PostgreSQL 17 refused the comparison (#1111).
    [Test]
    public void WithoutANamedKey_TheUniqueIndexOverANullableColumnIsUsed([Values] bool byScript)
    {
        const string index = ", { \"Name\": \"ux_nkd_id\", \"Unique\": true, \"IndexColumns\": \"id\" }";
        DeployTheTable(index);
        Exec($"UPDATE {Table("t")} SET w = 70 WHERE id IS NULL");

        Deliver(byScript, "Insert/Update/Delete", null, Rows.Replace("\"w\":7", "\"w\":70"), index: index);

        Assert.That(RowsWithoutAKey(), Is.EqualTo(1));
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.EqualTo(3));
    }

    // The deliveries deleted the row and put it back, or deleted it for good, and the reference went with it.
    [Test]
    public void ARowThatReferencesIt_KeepsItsReference([Values] bool byScript)
    {
        DeployTheTable();
        WriteFile("Tables", "kid.json", $$"""
            { {{Identity("kid")}}, "Columns": [ { "Name": "n", "DataType": "INT", "Nullable": true } ],
              "ForeignKeys": [ { "Name": "fk_nkd_kid", "Columns": "n", {{Related}}, "RelatedColumns": "w", "DeleteAction": "SET NULL" } ] }
            """);
        Deploy();
        Exec($"INSERT INTO {Table("kid")} (n) VALUES (7)");

        Deliver(byScript, "Insert/Update/Delete", "id", Rows);

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("kid")} WHERE n = 7"), Is.EqualTo(1));
    }

    // Xml leaves a NULL out, so no row of this file names the match column.
    [Test]
    public void AnXmlFileInWhichEveryKeyIsNull_FindsTheRow()
    {
        DeployTheTable();

        Deliver(false, "Insert/Update", "id", "<rows><row><c n=\"w\">7</c><c n=\"x\">8</c></row></rows>", encoding: "Xml");

        Assert.That(RowsWithoutAKey("w = 7 AND x = 8"), Is.EqualTo(1));
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.EqualTo(4));
    }

    /// <summary>The script as the release before this one wrote it: the match column compared with a plain =.</summary>
    protected abstract string ComparedWithEquals(string script);

    // The script would delete the row and store it anew, or fail on the unique column beside its key.
    [Test]
    public void AnEarlierScript_IsRefused_OnlyWhereARowsKeyIsNull([Values("Insert/Update", "Insert/Update/Delete")] string mergeType, [Values] bool whatIf)
    {
        DeployTheTable();

        var refused = Deliver(true, mergeType, "id", Rows, expectSuccess: false, whatIf: whatIf, edit: ComparedWithEquals);

        Assert.That(refused.Log.Where(l => l != null), Has.Some.Contains("has no value for 'id' (missing or null) in row 3, and the script finds a row by that column with a plain ="), string.Join("\n", refused.Log));
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.EqualTo(4), "nothing was changed");

        Deliver(true, mergeType, "id", Rows.Replace("\"id\":null", "\"id\":9").Replace("\"w\":7", "\"w\":9"), whatIf: whatIf, edit: ComparedWithEquals);
    }

    // Each of the two would change the one row of the table: which one stays is chance.
    [Test]
    public void TwoRowsWhoseKeyIsNull_AreRefused_WhereOneRowWouldTakeBoth([Values] bool byScript)
    {
        DeployTheTable();

        var run = Deliver(byScript, "Insert/Update", "id", "[{\"id\":null,\"w\":7,\"x\":8},{\"id\":null,\"w\":8,\"x\":9}]", expectSuccess: false);

        Assert.That(run.Log.Where(l => l != null), Has.Some.StartsWith("ERROR"), string.Join("\n", run.Log));
        Assert.That(RowsWithoutAKey("w = 7 AND x = 7"), Is.EqualTo(1), "the row as it was");
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.EqualTo(4));
    }
}
