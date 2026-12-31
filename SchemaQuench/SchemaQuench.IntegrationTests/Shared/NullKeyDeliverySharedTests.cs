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
        _asDataTongsWritesIt = false;
    }

    private bool _uniqueW = true;
    private bool _indexOnW = true;
    private bool _asDataTongsWritesIt;

    private const string IndexOnTheKey = ", { \"Name\": \"ix_nkd_id\", \"Unique\": false, \"IndexColumns\": \"id\" }";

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
            mySqlServerVersionNum: Platform.GetBasePlatform() == Platform.MySQL ? (int)Count("SELECT SUBSTRING_INDEX(VERSION(), '.', 1) * 100 + SUBSTRING_INDEX(SUBSTRING_INDEX(VERSION(), '.', 2), '.', -1)") : 0,
            contentFileToken: _asDataTongsWritesIt ? "t.tabledata" : null);
        WriteFile("After Scripts", "Populate t [ALWAYS].sql", edit == null ? script : edit(script));
        return Deploy(expectSuccess: expectSuccess, whatIf: whatIf);
    }

    protected long RowsWithoutAKey(string where = "1 = 1") => Count($"SELECT COUNT(*) FROM {Table("t")} WHERE id IS NULL AND {where}");

    [Test]
    public void ARowWhoseKeyIsNull_StaysOnce_AndIsNotWritten([Values] bool byScript, [Values("Insert/Update", "Insert/Update/Delete")] string mergeType, [Values("id", "*id")] string key, [Values] bool indexOnTheKey)
    {
        var index = indexOnTheKey ? IndexOnTheKey : "";
        DeployTheTable(index);
        LogWritesToTheRowWithoutAKey();

        Deliver(byScript, mergeType, key, Rows, index: index);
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

        Deliver(byScript, "Insert/Update", "id", Rows.Edited("\"x\":7", "\"x\":8"));

        Assert.That(RowsWithoutAKey("w = 7 AND x = 8"), Is.EqualTo(1));
    }

    // MySQL and MariaDB stored the row once more at each deploy.
    [Test]
    public void ARowWhoseKeyIsNull_IsNotStoredAgain_HoweverOftenItIsDeployed([Values] bool byScript)
    {
        DeployTheTable();

        Deliver(byScript, "Insert/Update", "id", Rows.Edited("\"w\":7,\"x\":7", "\"w\":70,\"x\":70"));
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

        Deliver(byScript, "Insert/Update/Delete", null, Rows.Edited("\"w\":7", "\"w\":70"), index: index);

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

        Deliver(true, mergeType, "id", Rows.Edited("\"id\":null", "\"id\":9").Edited("\"w\":7", "\"w\":9"), whatIf: whatIf, edit: ComparedWithEquals);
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
        Deliver(byScript, "Insert/Update", "id", rows.Edited("\"w\":8,\"x\":8}", "\"w\":8,\"x\":8},{\"id\":1,\"w\":1,\"x\":5}"), disableTriggers: true);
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
        foreach (var told in new[] { run, preview }.Select(r => r.Log.Where(l => l != null && !l.StartsWith(ErrorLogMark, StringComparison.Ordinal)).ToList()))
        {
            Assert.That(told, Has.Some.Match("wo rows of the data would change the same row of .*nkd_t"), "which table it is");
            Assert.That(told, Has.None.Contains("DECIMAL"), "a user has no number that does not convert");
        }
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.EqualTo(before));
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE w = 50 AND x = 5"), Is.EqualTo(1), "the row as it was");
    }

    // Compared so that a NULL is found, each row was looked for in the whole table or the whole file: 20,000 rows took minutes.
    [Test]
    public void ALargeFile_IsDeliveredInSeconds([Values] bool byScript, [Values] bool indexOnTheKey)
    {
        var index = indexOnTheKey ? IndexOnTheKey : "";
        _uniqueW = false;
        _asDataTongsWritesIt = true;
        DeployTheTable(index);
        // Statistics from before the first deploy make MySQL and MariaDB pass over an index, which they otherwise do only now and then.
        if (Platform.GetBasePlatform() == Platform.MySQL) Exec($"ALTER TABLE {Table("t")} STATS_PERSISTENT = 1, STATS_AUTO_RECALC = 0");
        // A server without a JSON_TABLE it can use reads the file value by value, which took 2026.12.0 as long.
        // Beside other work it took up to 33 seconds there, before and after a change that made it faster.
        var (others, seconds) = Platform.GetBasePlatform() == Platform.MySQL && TheServersLine().InParts ? (2000, 60) : (20000, 10);

        foreach (var (deploy, x) in new[] { (1, 1), (2, 1), (3, 3) })
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Deliver(byScript, "Insert/Update/Delete", "id", Among(others, $"{{\"id\":1,\"w\":1,\"x\":{x}}}", "{\"id\":null,\"w\":7,\"x\":7}"), index: index);

            Assert.That(watch.Elapsed.TotalSeconds, Is.LessThan(seconds), $"deploy {deploy}");
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.EqualTo(others + 2), $"deploy {deploy}: rows in all");
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE (id = 1 AND x = {x}) OR (id IS NULL AND w = 7)"), Is.EqualTo(2), $"deploy {deploy}: the changed row and the one whose key is NULL");
        }
    }

    // The delivery names the index that finds a row, and one that is not there is an error on MySQL and MariaDB.
    [Test]
    public void AnIndexThatTheSameDeployDropsOrRenames_IsNotAskedFor([Values] bool renamed)
    {
        DeployTheTable(IndexOnTheKey);

        Deliver(false, "Insert/Update/Delete", "id", Rows.Edited("\"x\":7", "\"x\":8"), index: renamed ? IndexOnTheKey.Edited("ix_nkd_id", "ix_nkd_other") : "");

        Assert.That(RowsWithoutAKey("w = 7 AND x = 8"), Is.EqualTo(1));
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.EqualTo(3));
    }

    // Another session can drop the index after it was read. Here the deploy drops it after the statements were written.
    [Test]
    public void AnIndexDroppedJustBeforeTheStatementsRun_FailsTheDeliveryByName_AndNothingIsStored()
    {
        if (Platform.GetBasePlatform() != Platform.MySQL) Assert.Ignore("Only a delivery to MySQL or MariaDB names an index.");
        DeployTheTable(IndexOnTheKey);
        var changed = Rows.Edited("\"x\":1}", "\"x\":10}").Edited("\"w\":2,\"x\":2}", "\"w\":2,\"x\":2},{\"id\":3,\"w\":3,\"x\":3}");

        var run = Deliver(true, "Insert/Update/Delete", "id", changed, expectSuccess: false, edit: script => { WriteTable(); return script; });

        Assert.That(string.Join("\n", run.Log), Does.Contain("ix_nkd_id"), "the message names the index");
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.EqualTo(4), "rows in all");
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE (id IN (1, 2, 9) AND id = x) OR (id IS NULL AND w = 7 AND x = 7)"), Is.EqualTo(4), "as they were");
    }

    [Test]
    public void AScriptWrittenWhereTheKeyHasAnIndex_RunsWhereItHasNone()
    {
        _asDataTongsWritesIt = true;
        DeployTheTable(IndexOnTheKey);
        string written = null;
        Deliver(true, "Insert/Update/Delete", "id", Rows, index: IndexOnTheKey, edit: s => written = s);
        DropTables();
        DeployTheTable();

        // MariaDB before 10.6 is sent its numbers as text.
        var changed = written.EditedByPattern("\"x\":(\"?)7", "\"x\":${1}8");
        WriteFile("After Scripts", "Populate t [ALWAYS].sql", changed);
        Deploy();

        Assert.That(RowsWithoutAKey("w = 7 AND x = 8"), Is.EqualTo(1));
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.EqualTo(3));
    }

    // Rows of one key are paired one by one, so the time grows with the square of their number.
    [Test]
    public void ManyRowsWhoseKeyIsNull_AreDeliveredWithinTheReferencesTime()
    {
        const int number = 2000;
        _uniqueW = false;
        DeployTheTable();
        var rows = "[" + string.Join(",", Enumerable.Range(1, number).Select(n => $"{{\"id\":null,\"w\":{n},\"x\":{n}}}")) + "]";
        Exec($"DELETE FROM {Table("t")}");

        for (var deploy = 1; deploy <= 2; deploy++)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Deliver(false, "Insert/Update/Delete", "id", rows);

            Assert.That(watch.Elapsed.TotalSeconds, Is.LessThan(30), $"deploy {deploy}");
            TestContext.Out.WriteLine($"{number} rows of one key, deploy {deploy}: {watch.Elapsed.TotalSeconds:0.0} s with the tool's whole run");
            Assert.That(RowsWithoutAKey(), Is.EqualTo(number), $"deploy {deploy}");
        }
    }

    private MySqlDeliveryLines.Line TheServersLine()
    {
        var version = Count("SELECT SUBSTRING_INDEX(VERSION(), '.', 1) * 10000 + SUBSTRING_INDEX(SUBSTRING_INDEX(VERSION(), '.', 2), '.', -1) * 100 + SUBSTRING_INDEX(SUBSTRING_INDEX(SUBSTRING_INDEX(VERSION(), '.', 3), '.', -1), '-', 1)");
        return MySqlDeliveryLines.All.Where(l => l.MariaDb == (Platform == Platform.MariaDb) && l.From <= version).MaxBy(l => l.From);
    }

    private int ServerVersionNum => (int)Count("SELECT SUBSTRING_INDEX(VERSION(), '.', 1) * 100 + SUBSTRING_INDEX(SUBSTRING_INDEX(VERSION(), '.', 2), '.', -1)");

    /// <summary>The delivery's own statements for this server, which must be those of its line, and must run on it.</summary>
    protected void TheStatementsForThisServer_AreThoseOfItsLine()
    {
        DeployTheTable();
        var line = TheServersLine();
        using var cmd = Connection.CreateCommand();
        string Written() => MergeScriptHelper.BuildMergeScript(Platform, cmd, SchemaOrDb, Prefix + "t", Among(300, "{\"id\":1,\"w\":1,\"x\":1}", "{\"id\":null,\"w\":7,\"x\":8}"), "id",
            mergeUpdate: true, mergeDelete: true, disableTriggers: false, tokenizeScripts: false, mergeFilter: null, mySqlServerVersionNum: ServerVersionNum);
        if (line.Refused)
        {
            Assert.That(Written, Throws.InstanceOf<NotSupportedException>());
            return;
        }
        var script = Written();
        var asked = "";
        if (line.HiddenIndex != null && Count($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = 'information_schema' AND TABLE_NAME = 'STATISTICS' AND COLUMN_NAME = '{line.HiddenIndex}'") == 1) asked = line.HiddenIndex;
        MySqlDeliveryLines.Hold(line, script, asked);

        Exec(script);
        Assert.That(RowsWithoutAKey("w = 7 AND x = 8"), Is.EqualTo(1));
    }

    /// <summary>
    /// Matches by a text column that only an index on its first characters holds, with enough rows that the server picks that index by
    /// itself. MySQL 8.0.11 to 8.0.15 then find no row, and each delivered one was stored again.
    /// </summary>
    protected void ARowUnderAPrefixIndex_IsFound(bool byScript, string mergeType, string key)
    {
        const string rows = "[{\"a\":1,\"c\":\"abcd1\",\"x\":1},{\"a\":1,\"c\":\"abcd2\",\"x\":20},{\"a\":1,\"c\":\"abcd3\",\"x\":30}]";
        string TheTable(string delivery) => $$"""
            { {{Identity("t")}}, "Columns": [ { "Name": "a", "DataType": "INT", "Nullable": true }, { "Name": "c", "DataType": "VARCHAR(20)", "Nullable": true }, { "Name": "x", "DataType": "INT", "Nullable": true } ]{{delivery}} }
            """;
        DeployResult Run(string data, bool expectSuccess = true)
        {
            if (!byScript)
            {
                WriteFile("", "t.tabledata", data);
                WriteFile("Tables", "t.json", TheTable($", \"DataDelivery\": {{ \"ContentFile\": \"t.tabledata\", \"MergeType\": \"{mergeType}\", \"MatchColumns\": \"{key}\" }}"));
                return Deploy(deliverData: true, expectSuccess: expectSuccess);
            }
            using var cmd = Connection.CreateCommand();
            WriteFile("After Scripts", "Populate t [ALWAYS].sql", MergeScriptHelper.BuildMergeScript(Platform, cmd, SchemaOrDb, Prefix + "t", data, key, mergeUpdate: true,
                mergeDelete: mergeType.EndsWith("Delete", StringComparison.Ordinal), disableTriggers: false, tokenizeScripts: false, mergeFilter: null, contentFileToken: "t.tabledata", mySqlServerVersionNum: ServerVersionNum));
            return Deploy(expectSuccess: expectSuccess);
        }
        WritePackageWith("", """{ "FolderPath": "After Scripts", "QuenchSlot": "After" }""", "After Scripts");
        WriteFile("Tables", "t.json", TheTable(""));
        Deploy();
        Exec($"INSERT INTO {Table("t")} (a, c, x) VALUES (1, 'abcd1', 1), (1, 'abcd2', 2), {string.Join(", ", Enumerable.Range(1000, 260).Select(n => $"(2, 'zz{n}', {n})"))}");
        Exec($"CREATE INDEX ix_nkd_c ON {Table("t")} ({(key == "c" ? "" : "a, ")}c(3))");
        Exec($"ANALYZE TABLE {Table("t")}");

        for (var deploy = 1; deploy <= 2; deploy++)
        {
            Run(rows);

            Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE a = 1"), Is.EqualTo(3), $"deploy {deploy}: the file's rows, once each");
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE (c = 'abcd1' AND x = 1) OR (c = 'abcd2' AND x = 20) OR (c = 'abcd3' AND x = 30)"), Is.EqualTo(3), $"deploy {deploy}: as delivered");
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE a = 2"), Is.EqualTo(mergeType.EndsWith("Delete", StringComparison.Ordinal) ? 0 : 260), $"deploy {deploy}: the others");
        }
        if (Count($"SELECT COUNT(*) FROM {Table("t")}") == 3) Exec($"INSERT INTO {Table("t")} (a, c, x) VALUES {string.Join(", ", Enumerable.Range(1000, 260).Select(n => $"(2, 'zz{n}', {n})"))}");
        Exec($"ANALYZE TABLE {Table("t")}");

        var twice = Run("[{\"a\":1,\"c\":\"abcd1\",\"x\":1},{\"a\":1,\"c\":\"abcd1\",\"x\":5}]", expectSuccess: false);

        Assert.That(Said(twice), Does.Match(TwoRows.ToString()), "two rows of one key, of which the table holds one");
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE c = 'abcd1' AND x = 1"), Is.EqualTo(1));
    }

    /// <summary>
    /// A DataTongs script written where a unique index holds the whole match column, run where only its first characters are indexed.
    /// MySQL 8.0.11 to 8.0.15 then found no row, and each deploy stored every delivered one again.
    /// </summary>
    protected void AScriptWrittenUnderAWholeIndex_FindsItsRowsUnderAPrefixIndex(bool tokenized, bool manyRows, string collation = null)
    {
        const string token = "t.tabledata";
        var delivered = new[] { "{\"c\":\"abcd1\",\"x\":1}", "{\"c\":\"abcd2\",\"x\":20}", "{\"c\":\"abcd3\",\"x\":30}" };
        var data = "[" + string.Join(",", delivered.Concat(Enumerable.Range(1000, manyRows ? 260 : 0).Select(n => $"{{\"c\":\"f{n}\",\"x\":3}}"))) + "]";
        WritePackageWith($", \"ScriptTokens\": {{ \"{token}\": \"<*File*>{token}\" }}", """{ "FolderPath": "After Scripts", "QuenchSlot": "After" }""", "After Scripts");
        WriteFile("", token, data);
        WriteFile("Tables", "t.json", $$"""
            { {{Identity("t")}}, "Columns": [ { "Name": "c", "DataType": "VARCHAR(20)", "Nullable": false{{(collation == null ? "" : $", \"Collation\": \"{collation}\"")}} }, { "Name": "x", "DataType": "INT", "Nullable": true } ] }
            """);
        Deploy();
        Exec($"CREATE UNIQUE INDEX ux_nkd_c ON {Table("t")} (c)");
        using (var cmd = Connection.CreateCommand())
            WriteFile("After Scripts", "Populate t [ALWAYS].sql", MergeScriptHelper.BuildMergeScript(Platform, cmd, SchemaOrDb, Prefix + "t", data, "c", mergeUpdate: true, mergeDelete: false,
                disableTriggers: false, tokenizeScripts: tokenized, mergeFilter: null, contentFileToken: token, mySqlServerVersionNum: ServerVersionNum));
        Exec($"DROP INDEX ux_nkd_c ON {Table("t")}");
        Exec($"INSERT INTO {Table("t")} (c, x) VALUES ('abcd1', 1), ('abcd2', 2), {string.Join(", ", Enumerable.Range(1000, 1000).Select(n => $"('zz{n}', {n})"))}");
        Exec($"CREATE INDEX ix_nkd_c ON {Table("t")} (c(3))");
        Exec($"ANALYZE TABLE {Table("t")}");

        for (var deploy = 1; deploy <= 2; deploy++)
        {
            Deploy();

            Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE (c = 'abcd1' AND x = 1) OR (c = 'abcd2' AND x = 20) OR (c = 'abcd3' AND x = 30)"), Is.EqualTo(3), $"deploy {deploy}: the file's first rows, as delivered");
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE c NOT LIKE 'zz%'"), Is.EqualTo(manyRows ? 263 : 3), $"deploy {deploy}: the file's rows, once each");
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE c LIKE 'zz%'"), Is.EqualTo(1000), $"deploy {deploy}: the others");
        }
    }

    /// <summary>
    /// The statements of a delivery of 20 rows into a table of 100,000, timed without the rest of the deploy. Under statistics taken while
    /// the table was empty the server reads all of it for each delivered row, unless it is told to use the index: 200 rows show it.
    /// </summary>
    protected void ASmallFile_IntoALargeTable(bool indexOnTheKey, double seconds, bool statisticsOfAnEmptyTable = false)
    {
        _uniqueW = false;
        DeployTheTable(indexOnTheKey ? IndexOnTheKey : "");
        var number = statisticsOfAnEmptyTable ? 200 : 20;
        var before = statisticsOfAnEmptyTable ? 0 : 4;
        if (statisticsOfAnEmptyTable)
        {
            Exec($"DELETE FROM {Table("t")}");
            Exec($"ALTER TABLE {Table("t")} STATS_PERSISTENT = 1, STATS_AUTO_RECALC = 0");
            Exec($"ANALYZE TABLE {Table("t")}");
        }
        const string digits = "(SELECT 0 d UNION ALL SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3 UNION ALL SELECT 4 UNION ALL SELECT 5 UNION ALL SELECT 6 UNION ALL SELECT 7 UNION ALL SELECT 8 UNION ALL SELECT 9)";
        Exec($"INSERT INTO {Table("t")} (id, w, x) SELECT 1000 + a.d + 10 * b.d + 100 * c.d + 1000 * e.d + 10000 * f.d, 5, 5 FROM {digits} a, {digits} b, {digits} c, {digits} e, {digits} f");
        var rows = "[" + string.Join(",", Enumerable.Range(1, number).Select(n => $"{{\"id\":{1000 + n * 400},\"w\":6,\"x\":6}}")) + "]";
        using var cmd = Connection.CreateCommand();
        var script = MergeScriptHelper.BuildMergeScript(Platform, cmd, SchemaOrDb, Prefix + "t", rows, "id", mergeUpdate: true, mergeDelete: false, disableTriggers: false, tokenizeScripts: false,
            mergeFilter: null, mySqlServerVersionNum: ServerVersionNum);
        Exec("SELECT 1");

        var watch = System.Diagnostics.Stopwatch.StartNew();
        Exec(script);
        watch.Stop();

        TestContext.Out.WriteLine($"{number} rows into 100,000, index on the key {indexOnTheKey}: {watch.Elapsed.TotalSeconds:0.00} s");
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE x = 6"), Is.EqualTo(number), "the delivered rows");
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.EqualTo(100000 + before), "rows in all");
        Assert.That(watch.Elapsed.TotalSeconds, Is.LessThan(seconds));
    }

    /// <summary>The server refuses the check for two rows of one key, for a reason of its own: the preview says that it could not compare them.</summary>
    protected void APreviewThatCannotCheckAScript_SaysSo(int others)
    {
        _asDataTongsWritesIt = true;
        DeployTheTable();

        var preview = Deliver(true, "Insert/Update", "id", Among(others, "{\"id\":5,\"w\":50,\"x\":5}", "{\"id\":5,\"w\":51,\"x\":6}"), whatIf: true,
            edit: script => script.EditedByPattern("(?m)^-- SchemaSmith: every row is checked", "DO no_such_function();\n-- SchemaSmith: every row is checked"));

        Assert.That(preview.Log.Where(l => l != null), Has.Some.Contains("two rows with one key, and they cannot be compared with the table as it is now").And.Some.Contains("no_such_function"), string.Join("\n", preview.Log));
    }

    /// <summary>Delivers by a text key under an index of this kind, which must change neither the rows that are found nor the exit code.</summary>
    protected void DeliverUnderAnIndex(string createIndex, bool byScript)
    {
        WritePackageWith("", """{ "FolderPath": "After Scripts", "QuenchSlot": "After" }""", "After Scripts");
        string TheTable(string delivery) => $$"""
            { {{Identity("t")}}, "Columns": [ { "Name": "c", "DataType": "VARCHAR(20)", "Nullable": true }, { "Name": "x", "DataType": "INT", "Nullable": true } ]{{delivery}} }
            """;
        WriteFile("Tables", "t.json", TheTable(""));
        Deploy();
        Exec($"INSERT INTO {Table("t")} (c, x) VALUES ('abcd1', 1), ('abcd2', 2), ('ABCD9', 9), ('abc', 3), (NULL, 4)");
        if (createIndex != "") Exec(createIndex);
        const string rows = "[{\"c\":\"abcd1\",\"x\":1},{\"c\":\"abcd2\",\"x\":20},{\"c\":\"abcd3\",\"x\":30},{\"c\":null,\"x\":40}]";

        for (var deploy = 0; deploy < 2; deploy++)
        {
            if (byScript)
            {
                using var cmd = Connection.CreateCommand();
                WriteFile("After Scripts", "Populate t [ALWAYS].sql", MergeScriptHelper.BuildMergeScript(Platform, cmd, SchemaOrDb, Prefix + "t", rows, "c", mergeUpdate: true, mergeDelete: true, disableTriggers: false,
                    tokenizeScripts: false, mergeFilter: null, contentFileToken: "t.tabledata",
                    mySqlServerVersionNum: (int)Count("SELECT SUBSTRING_INDEX(VERSION(), '.', 1) * 100 + SUBSTRING_INDEX(SUBSTRING_INDEX(VERSION(), '.', 2), '.', -1)")));
            }
            else
            {
                WriteFile("", "t.tabledata", rows);
                WriteFile("Tables", "t.json", TheTable(", \"DataDelivery\": { \"ContentFile\": \"t.tabledata\", \"MergeType\": \"Insert/Update/Delete\", \"MatchColumns\": \"c\" }"));
            }
            Deploy(deliverData: true);

            Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.EqualTo(4), "rows in all");
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE (c = 'abcd1' AND x = 1) OR (c = 'abcd2' AND x = 20) OR (c = 'abcd3' AND x = 30) OR (c IS NULL AND x = 40)"), Is.EqualTo(4), "each as delivered");
        }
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
