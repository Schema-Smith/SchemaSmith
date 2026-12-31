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
    protected override bool ExpectedFailuresMustFail => true;

    protected const string Prefix = "nkd_";
    private const string Rows = "[{\"id\":1,\"w\":1,\"x\":1},{\"id\":2,\"w\":2,\"x\":2},{\"id\":null,\"w\":7,\"x\":7}]";

    protected override string ProductName => "NullKeyDeliveryProduct";
    protected virtual string Identity(string name) => $"\"Name\": \"{Prefix}{name}\"";
    protected virtual string Related => $"\"RelatedTable\": \"{Prefix}t\"";
    protected virtual string PrimaryKey(string name) => "PRIMARY";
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
        _uniqueW = true;
        _indexOnW = true;
    }

    private bool _uniqueW = true;
    private bool _indexOnW = true;

    protected void WriteTable(string delivery = "", string index = "")
    {
        var indexOnW = _indexOnW ? $"{{ \"Name\": \"ux_nkd_w\", \"Unique\": {(_uniqueW ? "true" : "false")}, \"IndexColumns\": \"w\" }}" : "";
        WriteFile("Tables", "t.json", $$"""
            { {{Identity("t")}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": true }, { "Name": "w", "DataType": "INT", "Nullable": false }, { "Name": "x", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ {{indexOnW}}{{index}} ]{{delivery}} }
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

    protected DeployResult Deliver(bool byScript, string mergeType, string key, string rows, string encoding = "Json", bool expectSuccess = true, bool whatIf = false, Func<string, string> edit = null, string index = "", bool disableTriggers = false)
    {
        if (!byScript)
        {
            WriteTable($", \"DataDelivery\": {{ \"ContentFile\": \"t.tabledata\", \"MergeType\": \"{mergeType}\", \"ContentEncoding\": \"{encoding}\", \"MergeDisableTriggers\": {(disableTriggers ? "true" : "false")}{(key == null ? "" : $", \"MatchColumns\": \"{key}\"")} }}", index);
            WriteFile("", "t.tabledata", rows);
            return Deploy(expectSuccess: expectSuccess, whatIf: whatIf, deliverData: true);
        }
        using var cmd = Connection.CreateCommand();
        key ??= MergeScriptHelper.GetKeyColumns(Platform, cmd, SchemaOrDb, Prefix + "t");
        var script = MergeScriptHelper.BuildMergeScript(Platform, cmd, SchemaOrDb, Prefix + "t", rows, key,
            mergeUpdate: true, mergeDelete: mergeType.EndsWith("Delete", StringComparison.Ordinal), disableTriggers: disableTriggers, tokenizeScripts: false, mergeFilter: null,
            pgServerVersionNum: Platform.GetBasePlatform() == Platform.PostgreSQL ? (int)Count("SELECT current_setting('server_version_num')::int / 10000") : 0,
            mySqlServerVersionNum: Platform.GetBasePlatform() == Platform.MySQL ? (int)Count("SELECT SUBSTRING_INDEX(VERSION(), '.', 1) * 100 + SUBSTRING_INDEX(SUBSTRING_INDEX(VERSION(), '.', 2), '.', -1)") : 0);
        WriteFile("After Scripts", "Populate t [ALWAYS].sql", edit == null ? script : edit(script));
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

    /// <summary>For the engines whose delivery can turn triggers off. The deploy shows that the state read here tells when one was.</summary>
    protected void APreviewLeavesTheTableAlone(bool byScript, string x, Func<string> state)
    {
        DeployTheTable();
        LogWritesToTheRowWithoutAKey();
        var rows = $"[{{\"id\":null,\"w\":7,\"x\":7}},{{\"id\":null,\"w\":8,\"x\":{x}}}]";
        if (x == "8") Exec($"INSERT INTO {Table("t")} (id, w, x) VALUES (NULL, 8, 8)");
        else rows = "[{\"id\":null,\"w\":7,\"x\":7},{\"id\":null,\"w\":70,\"x\":9}]";
        Exec($"DELETE FROM {Table("log")}");
        var before = state();

        var preview = Deliver(byScript, "Insert/Update", "id", rows, expectSuccess: x == "8", whatIf: true, disableTriggers: true);

        if (x != "8") Assert.That(Said(preview), Does.Match(TwoRows.ToString()), "the preview refuses");
        Assert.That(state(), Is.EqualTo(before), "the triggers and the rows, as they were");
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("log")}"), Is.Zero);
        if (x != "8") return;
        Deliver(byScript, "Insert/Update", "id", rows.Replace("\"w\":8,\"x\":8}", "\"w\":8,\"x\":8},{\"id\":1,\"w\":1,\"x\":5}"), disableTriggers: true);
        Assert.That(state(), Is.Not.EqualTo(before), "the deploy does turn them off");
    }

    // More rows than MariaDB before 10.6 is sent at once, so that the rows of one key reach it in two parts.
    // An expected failure is not asserted on by the deploy itself: what it said is.
    private static string Said(DeployResult r) => r.Log.Where(l => l != null).SelectMany(l => TwoRows.Matches(l)).Select(m => m.Value).FirstOrDefault() ?? string.Join("\n", r.Log);

    private static readonly System.Text.RegularExpressions.Regex TwoRows = new("[Tt]wo rows of the data [^\\r\\n.']+");

    private static string Among(int others, params string[] rows) =>
        "[" + string.Join(",", rows[..1].Concat(Enumerable.Range(1000, others).Select(n => $"{{\"id\":{n},\"w\":{n},\"x\":0}}")).Concat(rows[1..])) + "]";

    // A unique index lets several rows be NULL, and such a table was refused straight after its extraction, or its rows were stored again.
    [Test]
    public void RowsWhoseKeyIsNull_ThatTheTableHoldsAsTheyAre_AreLeftAlone([Values] bool byScript, [Values("Insert/Update", "Insert/Update/Delete")] string mergeType,
        [Values("id", "*id")] string key, [Values(0, 60)] int others)
    {
        DeployTheTable();
        Exec($"DELETE FROM {Table("t")} WHERE id IS NOT NULL");
        Exec($"INSERT INTO {Table("t")} (id, w, x) VALUES (NULL, 8, 7), (NULL, 9, NULL)");
        LogWritesToTheRowWithoutAKey();
        var rows = Among(others, "{\"id\":null,\"w\":7,\"x\":7}", "{\"id\":null,\"w\":8,\"x\":7}", "{\"id\":null,\"w\":9,\"x\":null}");

        Deliver(byScript, mergeType, key, rows, whatIf: true);
        Deliver(byScript, mergeType, key, rows);
        Deploy(deliverData: true);

        Assert.Multiple(() =>
        {
            Assert.That(RowsWithoutAKey("((w IN (7, 8) AND x = 7) OR (w = 9 AND x IS NULL))"), Is.EqualTo(3), "the rows as they were");
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("log")}"), Is.Zero, "writes to them");
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.EqualTo(3 + others), "rows in all");
        });
    }

    // With the mark, the release overwrote one of two such rows with the other on MySQL and MariaDB, exit 0, and swapped or rewrote them elsewhere.
    [Test]
    public void TwoRowsWhoseKeyIsNull_AreLeftAlone_OrRefusedWhereOneHasChanged([Values("differ", "are the same", "one has changed")] string rows, [Values] bool byScript,
        [Values("Insert/Update", "Insert/Update/Delete")] string mergeType, [Values("id", "*id")] string key)
    {
        var (stored, delivered) = rows switch { "differ" => (8, "8,\"x\":8"), "are the same" => (7, "7,\"x\":7"), _ => (8, "8,\"x\":9") };
        var refused = rows == "one has changed";
        _uniqueW = rows != "are the same";
        DeployTheTable();
        Exec($"DELETE FROM {Table("t")} WHERE id IS NOT NULL");
        Exec($"INSERT INTO {Table("t")} (id, w, x) VALUES (NULL, {stored}, {stored})");
        LogWritesToTheRowWithoutAKey();
        var file = $"[{{\"id\":null,\"w\":7,\"x\":7}},{{\"id\":null,\"w\":{delivered}}}]";

        for (var deploy = 1; deploy <= 2; deploy++)
        {
            var preview = Deliver(byScript, mergeType, key, file, expectSuccess: !refused, whatIf: true);
            var run = Deliver(byScript, mergeType, key, file, expectSuccess: !refused);
            if (!refused) continue;
            Assert.That(Said(run), Does.Match(TwoRows.ToString()), $"deploy {deploy}");
            Assert.That(Said(preview), Is.EqualTo(Said(run)), $"the preview before deploy {deploy}");
        }

        Assert.Multiple(() =>
        {
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("log")}"), Is.Zero, "writes to them");
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.EqualTo(2), "rows in all");
            Assert.That(RowsWithoutAKey("w = 7 AND x = 7"), Is.EqualTo(rows == "are the same" ? 2 : 1), "the first, as it was");
            Assert.That(RowsWithoutAKey($"w = {stored} AND x = {stored}"), Is.EqualTo(rows == "are the same" ? 2 : 1), "the second, as it was");
        });
    }

    // The first deploy stored both, exit 0, and the next refused the same file.
    [TestCase(false, 0, true)]
    [TestCase(true, 0, true)]
    [TestCase(false, 60, true)]
    [TestCase(true, 60, true)]
    [TestCase(false, 0, false, TestName = "{m}(declared, no index at all)")]
    [TestCase(true, 0, false, TestName = "{m}(by script, no index at all)")]
    public void TwoRowsOfOneKey_AreDeliveredOnce_AndLeftAloneByEachLaterDeploy(bool byScript, int others, bool uniqueIndexOnW)
    {
        _indexOnW = uniqueIndexOnW;
        DeployTheTable();
        var rows = Among(others, "{\"id\":5,\"w\":50,\"x\":5}", "{\"id\":5,\"w\":51,\"x\":6}", "{\"id\":1,\"w\":1,\"x\":3}");

        for (var deploy = 1; deploy <= 3; deploy++)
        {
            Deliver(byScript, "Insert/Update", "id", rows, whatIf: true);
            Deliver(byScript, "Insert/Update", "id", rows);

            Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE id = 5 AND ((w = 50 AND x = 5) OR (w = 51 AND x = 6))"), Is.EqualTo(2), $"deploy {deploy}");
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.EqualTo(5 + others + 1), $"deploy {deploy}: rows in all");
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE id = 1 AND x = 3"), Is.EqualTo(1), "a row whose key is the only one is updated");
        }
    }

    // An insert-only delivery in parts skipped the second of two new rows, without a word.
    [Test]
    public void TwoNewRowsOfOneKey_AreBothInserted([Values(0, 60)] int others)
    {
        DeployTheTable();

        Deliver(false, "Insert", "id", Among(others, "{\"id\":5,\"w\":50,\"x\":5}", "{\"id\":5,\"w\":51,\"x\":6}"));

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE id = 5"), Is.EqualTo(2));
    }

    // Such rows go in first and their references after: in parts, the second new row of a key was left out, without a word.
    [Test]
    public void TwoNewRowsOfOneKey_AreBothInserted_IntoATableThatReferencesItself([Values("Insert", "Insert/Update")] string mergeType, [Values(0, 60)] int others)
    {
        WritePackage("");
        WriteFile("Tables", "kid.json", $$"""
            { {{Identity("kid")}}, "Columns": [ { "Name": "n", "DataType": "INT", "Nullable": false }, { "Name": "k", "DataType": "INT", "Nullable": false }, { "Name": "up", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "{{PrimaryKey("kid")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "n" } ],
              "ForeignKeys": [ { "Name": "fk_nkd_up", "Columns": "up", {{Related.Replace("nkd_t", "nkd_kid")}}, "RelatedColumns": "n" } ],
              "DataDelivery": { "ContentFile": "kid.tabledata", "MergeType": "{{mergeType}}", "MatchColumns": "k" } }
            """);
        var rows = Enumerable.Range(2, others).Select(n => $"{{\"n\":{n},\"k\":{1000 + n},\"up\":1}}").Prepend("{\"n\":1,\"k\":5,\"up\":null}").Append("{\"n\":99,\"k\":5,\"up\":null}");
        WriteFile("", "kid.tabledata", $"[{string.Join(",", rows)}]");

        for (var deploy = 0; deploy < 2; deploy++) Deploy(deliverData: true);

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("kid")} WHERE k = 5 AND n IN (1, 99) AND up IS NULL"), Is.EqualTo(2));
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("kid")} WHERE up = 1"), Is.EqualTo(others), "the references of the others");
    }

    // The table holds one of the two: the other would change it, or be lost.
    [Test]
    public void TwoRowsOfOneKey_AreRefused_WhereTheTableHoldsOnlyOneOfThem([Values] bool byScript, [Values("5", "null")] string id, [Values(0, 60)] int others)
    {
        DeployTheTable();
        Exec($"DELETE FROM {Table("t")} WHERE id IS NULL");
        Exec($"INSERT INTO {Table("t")} (id, w, x) VALUES ({id}, 50, 5)");
        var before = Count($"SELECT COUNT(*) FROM {Table("t")}");

        var rows = Among(others, $"{{\"id\":{id},\"w\":50,\"x\":5}}", $"{{\"id\":{id},\"w\":51,\"x\":6}}");
        var preview = Deliver(byScript, "Insert/Update", "id", rows, expectSuccess: false, whatIf: true);
        var run = Deliver(byScript, "Insert/Update", "id", rows, expectSuccess: false);

        Assert.That(Said(run), Does.Match(TwoRows.ToString()), "the deploy");
        Assert.That(Said(preview), Is.EqualTo(Said(run)), "the preview says the same, before it says what it compared with");
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.EqualTo(before));
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE w = 50 AND x = 5"), Is.EqualTo(1), "the row as it was");
    }

    // The preview runs no script, so it cannot know what one would change. It says so where it refuses.
    [Test]
    public void AScriptThatPutsTheRowsRightFirst_IsNotCountedByThePreview_WhichSaysSo()
    {
        DeployTheTable();
        Exec($"INSERT INTO {Table("t")} (id, w, x) VALUES (NULL, 8, 8)");
        WritePackageWith("", """{ "FolderPath": "Before Scripts", "QuenchSlot": "Before" }""", "Before Scripts");
        WriteFile("Before Scripts", "repair.sql", $"UPDATE {Table("t")} SET x = 9 WHERE w = 8");
        const string rows = "[{\"id\":null,\"w\":7,\"x\":7},{\"id\":null,\"w\":8,\"x\":9}]";

        var preview = Deliver(false, "Insert/Update", "id", rows, expectSuccess: false, whatIf: true);
        Deliver(false, "Insert/Update", "id", rows);

        Assert.That(preview.Log.Where(l => l != null), Has.Some.Contains("two rows of the data").IgnoreCase
            .And.Contains("(compared with the table as it is now; a script earlier in this run that changes these rows is not counted)"), string.Join("\n", preview.Log));
        Assert.That(RowsWithoutAKey("((w = 7 AND x = 7) OR (w = 8 AND x = 9))"), Is.EqualTo(2));
    }

    // 2026.12.0 found such a row where another column of the file had a unique index, and added it again where none had. The
    // third row is not in the file.
    protected void DeliverByAVector(bool byScript, bool uniqueIndexOnU)
    {
        const string rows = """[ { "k": "AACAPwAAAEA=", "u": 1, "x": 2 }, { "k": null, "u": 2, "x": 6 } ]""";
        var index = uniqueIndexOnU ? "{ \"Name\": \"ux_nkd_u\", \"Unique\": true, \"IndexColumns\": \"u\" }" : "";
        void Write(string delivery) => WriteFile("Tables", "t.json", $$"""
            { {{Identity("t")}}, "Columns": [ { "Name": "k", "DataType": "VECTOR(2)", "Nullable": true }, { "Name": "u", "DataType": "INT", "Nullable": false }, { "Name": "x", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ {{index}} ]{{delivery}} }
            """);
        WritePackageWith("", """{ "FolderPath": "After Scripts", "QuenchSlot": "After" }""", "After Scripts");
        Write("");
        Deploy();
        Exec($"INSERT INTO {Table("t")} (k, u, x) VALUES (X'0000803F00000040', 1, 1), (NULL, 2, 5), (X'0000404000008040', 3, 9)");

        if (byScript) Deliver(true, "Insert/Update/Delete", "k", rows);
        else
        {
            Write(", \"DataDelivery\": { \"ContentFile\": \"t.tabledata\", \"MergeType\": \"Insert/Update/Delete\", \"MatchColumns\": \"k\" }");
            WriteFile("", "t.tabledata", rows);
            Deploy(deliverData: true);
        }
        Deploy(deliverData: true);

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.EqualTo(2), "rows in all");
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE (HEX(k) = '0000803F00000040' AND x = 2) OR (k IS NULL AND x = 6)"), Is.EqualTo(2), "each updated in place");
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
