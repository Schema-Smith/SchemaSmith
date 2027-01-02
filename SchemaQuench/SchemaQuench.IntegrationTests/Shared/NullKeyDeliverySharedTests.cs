// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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
        var isSqlServer = Platform.GetBasePlatform() == Platform.SqlServer;
        if (Count($"SELECT COUNT(*) FROM {(isSqlServer ? $"[{MainDb}]." : "")}INFORMATION_SCHEMA.TABLE_CONSTRAINTS WHERE CONSTRAINT_NAME = 'fk_nkd_x'{(Platform.GetBasePlatform() == Platform.MySQL ? $" AND TABLE_SCHEMA = '{MainDb}'" : "")}") > 0)
            Exec($"ALTER TABLE {Table("t")} DROP {(Platform.GetBasePlatform() == Platform.MySQL ? "FOREIGN KEY" : "CONSTRAINT")} fk_nkd_x");
        foreach (var name in new[] { "leaf", "kid", "t", "log", "old" }) Exec(DropSql(name));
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
            mergeUpdate: mergeType.Contains("Update", StringComparison.Ordinal), mergeDelete: mergeType.EndsWith("Delete", StringComparison.Ordinal), disableTriggers: disableTriggers, tokenizeScripts: false, mergeFilter: null,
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

    // No column of the table is NOT NULL. Its file says so, and the preview knows from it what the deploy will find.
    [Test]
    public void AnEarlierScript_ForATableTheRunCreates_IsRefusedByThePreviewToo_WhereARowsKeyIsNull([Values("Insert/Update", "Insert/Update/Delete")] string mergeType)
    {
        void Write(string rows, bool expectSuccess)
        {
            DeployTheTable();
            Deliver(true, mergeType, "id", rows, expectSuccess: expectSuccess, whatIf: true, edit: ComparedWithEquals);
            Exec(DropSql("t"));
            WriteFile("Tables", "t.json", $$"""
                { {{Identity("t")}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": true }, { "Name": "w", "DataType": "INT", "Nullable": true }, { "Name": "x", "DataType": "INT", "Nullable": true } ],
                  "Indexes": [ { "Name": "ux_nkd_w", "Unique": true, "IndexColumns": "w" } ] }
                """);
        }

        Write(Rows.Edited("\"id\":null", "\"id\":9").Edited("\"w\":7", "\"w\":9"), expectSuccess: true);
        Assert.That(Deploy(whatIf: true).Log.Where(l => l != null), Has.None.Contains("for 'id'"), "every row has its key");

        Write(Rows, expectSuccess: false);
        foreach (var whatIf in new[] { true, false })
            Assert.That(Deploy(expectSuccess: false, whatIf: whatIf).Log.Where(l => l != null),
                Has.Some.Contains("has no value for 'id' (missing or null) in row 3, and the script finds a row by that column with a plain ="), $"preview: {whatIf}");
    }

    // The script of a release before this one is the same but for its check of two rows with one key: that one does not see this.
    [Test]
    public void ARowOfAScript_ThatMatchesDifferentRowsOfTheTable_IsRefused([Values("Insert/Update", "Insert/Update/Delete")] string mergeType, [Values] bool oneIsAsInTheData)
    {
        DeployTheTable();
        Exec($"INSERT INTO {Table("t")} (id, w, x) VALUES (5, 5, 1), (5, 6, 2)");
        var rows = $"[{{\"id\":5,\"w\":5,\"x\":{(oneIsAsInTheData ? 1 : 3)}}},{{\"id\":1,\"w\":1,\"x\":4}}]";
        const string said = "has 1 row where id = 5, and the table has 2, which differ from each other. The script would write that row's values into each of them.";

        var previewed = Deliver(true, mergeType, "id", rows, whatIf: true);
        var preview = previewed.Log.Where(l => l != null && l.Contains("where id = 5", StringComparison.Ordinal)).ToList();
        var refused = Deliver(true, mergeType, "id", rows, expectSuccess: false);

        Assert.That(preview, Has.Count.EqualTo(1).And.Some.StartsWith("WARN ").And.Some.Match($"The deploy would fail\\. The data in Populate t \\[ALWAYS\\]\\.sql {said.Replace(".", "\\.")}"));
        Assert.That(previewed.WouldFail(), Does.Match($@"^\S+ .*After Scripts/Populate t \[ALWAYS\]\.sql: The data in Populate t \[ALWAYS\]\.sql {said.Replace(".", "\\.")}[^;]*$"));
        Assert.That(refused.Log.Where(l => l != null), Has.Some.Contains(said).And.Contains("KeyColumns"), string.Join("\n", refused.Log));
        Assert.That(refused.WouldFail(), Is.Empty, "a deploy records no such row");
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE (id = 5 AND w = 5 AND x = 1) OR (id = 5 AND w = 6 AND x = 2) OR (id = 1 AND x = 1)"), Is.EqualTo(3), "nothing was changed");
    }

    // Nothing tells them apart, so nothing is lost.
    [Test]
    public void ARowOfAScript_ThatMatchesRowsThatAreAlike_IsDelivered([Values("Insert/Update", "Insert/Update/Delete")] string mergeType)
    {
        _uniqueW = false;
        DeployTheTable();
        Exec($"INSERT INTO {Table("t")} (id, w, x) VALUES (5, 5, 1), (5, 5, 1)");

        var run = Deliver(true, mergeType, "id", "[{\"id\":5,\"w\":5,\"x\":3}]");

        Assert.That(run.Log.Where(l => l != null), Has.None.Contains("differ from each other"));
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE id = 5 AND x = 3"), Is.EqualTo(2));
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

        var preview = Deliver(byScript, "Insert/Update", "id", rows, whatIf: true, disableTriggers: true);

        Assert.That(WouldFail(preview), Has.Length.EqualTo(x == "8" ? 0 : 1), "what the preview warns of");
        Assert.That(state(), Is.EqualTo(before), "the triggers and the rows, as they were");
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("log")}"), Is.Zero);
        if (x != "8") return;
        Deliver(byScript, "Insert/Update", "id", rows.Edited("\"w\":8,\"x\":8}", "\"w\":8,\"x\":8},{\"id\":1,\"w\":1,\"x\":5}"), disableTriggers: true);
        Assert.That(state(), Is.Not.EqualTo(before), "the deploy does turn them off");
    }

    // More rows than MariaDB before 10.6 is sent at once, so that the rows of one key reach it in two parts.
    // An expected failure is not asserted on by the deploy itself: what it said is.
    private static string Said(DeployResult r) => r.Log.Where(l => l != null).SelectMany(l => TwoRows.Matches(l)).Select(m => m.Value).FirstOrDefault() ?? string.Join("\n", r.Log);

    // Logged as a warning, which --ExitNonZeroOnWarning counts.
    // Each is a row of the summary too.
    private static string[] WouldFail(DeployResult r)
    {
        string[] warned = [.. r.Log.Where(l => l != null && l.StartsWith("WARN ", StringComparison.Ordinal) && l.Contains("The deploy would fail. Two rows of the data would change the same row of", StringComparison.Ordinal))];
        Assert.That(r.Audit.Count(a => a.Action == "wouldFail"), Is.EqualTo(warned.Length), r.WouldFail());
        return warned;
    }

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
            var preview = Deliver(byScript, mergeType, key, file, whatIf: true);
            var run = Deliver(byScript, mergeType, key, file, expectSuccess: !refused);
            Assert.That(WouldFail(preview), Has.Length.EqualTo(refused ? 1 : 0), $"what the preview before deploy {deploy} warns of");
            if (!refused) continue;
            Assert.That(Said(run), Does.Match(TwoRows.ToString()), $"deploy {deploy}");
            Assert.That(Said(preview), Is.EqualTo(Said(run)).IgnoreCase, $"the preview before deploy {deploy}");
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

    // Each reference was looked up by the key alone: one of the two rows got both, or the delivery was refused with its first step stored.
    [Test]
    public void NewRowsOfOneKey_KeepTheirOwnReferences([Values("Insert", "Insert/Update", "Insert/Update/Delete")] string mergeType, [Values(0, 60)] int others)
    {
        WritePackage("");
        WriteFile("Tables", "kid.json", $$"""
            { {{Identity("kid")}}, "Columns": [ { "Name": "n", "DataType": "INT", "Nullable": false }, { "Name": "k", "DataType": "INT", "Nullable": false }, { "Name": "up", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "{{PrimaryKey("kid")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "n" } ],
              "ForeignKeys": [ { "Name": "fk_nkd_up", "Columns": "up", {{Related.Replace("nkd_t", "nkd_kid")}}, "RelatedColumns": "n" } ],
              "DataDelivery": { "ContentFile": "kid.tabledata", "MergeType": "{{mergeType}}", "MatchColumns": "k" } }
            """);
        var rows = Enumerable.Range(100, others).Select(n => $"{{\"n\":{n},\"k\":{1000 + n},\"up\":2}}").Prepend("{\"n\":1,\"k\":5,\"up\":null}")
            .Concat(["{\"n\":2,\"k\":6,\"up\":1}", "{\"n\":3,\"k\":5,\"up\":2}", "{\"n\":4,\"k\":5,\"up\":1}"]);
        WriteFile("", "kid.tabledata", $"[{string.Join(",", rows)}]");

        for (var deploy = 1; deploy <= 2; deploy++)
        {
            Deploy(deliverData: true);
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("kid")} WHERE (n = 1 AND k = 5 AND up IS NULL) OR (n = 2 AND k = 6 AND up = 1) OR (n = 3 AND k = 5 AND up = 2) OR (n = 4 AND k = 5 AND up = 1)"), Is.EqualTo(4), $"deploy {deploy}");
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("kid")} WHERE up = 2 AND k > 1000"), Is.EqualTo(others), $"deploy {deploy}: the others");
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("kid")}"), Is.EqualTo(others + 4), $"deploy {deploy}: rows in all");
        }
    }

    /// <summary>A key column that numbers itself, as the package declares it.</summary>
    protected abstract string NumberedColumn { get; }

    // Four of the rows differ in nothing but their reference.
    private const string AlikeRows = "{\"k\":5,\"v\":1,\"up\":1},{\"k\":5,\"v\":1,\"up\":2},{\"k\":6,\"v\":1,\"up\":3},{\"k\":5,\"v\":1,\"up\":2},{\"k\":5,\"v\":1,\"up\":null},{\"k\":5,\"v\":2,\"up\":3}";

    private void WriteKidAndParent(string mergeType, bool numbered, string rows)
    {
        WritePackage("");
        WriteTable(", \"DataDelivery\": { \"ContentFile\": \"t.tabledata\", \"MergeType\": \"Insert/Update\", \"MatchColumns\": \"w\" }");
        WriteFile("", "t.tabledata", "[{\"id\":1,\"w\":1,\"x\":1},{\"id\":2,\"w\":2,\"x\":2},{\"id\":3,\"w\":3,\"x\":3}]");
        WriteFile("Tables", "kid.json", $$"""
            { {{Identity("kid")}}, "Columns": [ {{(numbered ? NumberedColumn + ", " : "")}}{ "Name": "k", "DataType": "INT", "Nullable": false }, { "Name": "v", "DataType": "INT", "Nullable": true }, { "Name": "up", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ {{(numbered ? $$"""{ "Name": "{{PrimaryKey("kid")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "n" }""" : "")}} ],
              "ForeignKeys": [ { "Name": "fk_nkd_up", "Columns": "up", {{Related}}, "RelatedColumns": "w" } ],
              "DataDelivery": { "ContentFile": "kid.tabledata", "MergeType": "{{mergeType}}", "MatchColumns": "k" } }
            """);
        WriteFile("", "kid.tabledata", $"[{rows}]");
    }

    private long Kids(string where) => Count($"SELECT COUNT(*) FROM {Table("kid")} WHERE {where}");

    private static string Kid(int k) => $"{{\"k\":{k},\"v\":1,\"up\":1}}";

    [Test]
    public void NewRowsAlikeInAllButTheReference_KeepTheirOwnReferences([Values("Insert", "Insert/Update", "Insert/Update/Delete")] string mergeType, [Values] bool numbered, [Values(0, 60)] int others)
    {
        WriteKidAndParent(mergeType, numbered, string.Join(",", Enumerable.Range(1000, others).Select(Kid).Append(AlikeRows)));
        Deploy(whatIf: true, deliverData: true);
        for (var deploy = 1; deploy <= 2; deploy++)
        {
            Deploy(deliverData: true);
            Assert.That(new[] { "v = 1 AND up = 1", "v = 1 AND up = 2", "v = 1 AND up IS NULL", "v = 2 AND up = 3", "v IS NOT NULL" }.Select(w => Kids($"k = 5 AND {w}")), Is.EqualTo(new long[] { 1, 2, 1, 1, 5 }), $"deploy {deploy}");
            Assert.That(Kids("k = 6 AND up = 3"), Is.EqualTo(1), $"deploy {deploy}");
            Assert.That(Kids("k >= 1000 AND up = 1"), Is.EqualTo(others), $"deploy {deploy}: the others");
        }
    }

    // Only the rows of one key leave v out in the Xml form, as an extraction writes a NULL.
    [Test]
    public void NewRowsOfOneKey_InAnXmlFile_KeepTheirOwnReferences([Values("Insert", "Insert/Update")] string mergeType)
    {
        WriteKidAndParent(mergeType, false, "");
        WriteFile("Tables", "kid.json", File.ReadAllText(Path.Join(TemplateDir, "Tables", "kid.json")).Edited("\"ContentFile\": \"kid.tabledata\"", "\"ContentFile\": \"kid.tabledata\", \"ContentEncoding\": \"Xml\""));
        static string Row(int k, int? v, int up) => $"<row><c n=\"k\">{k}</c>{(v == null ? "" : $"<c n=\"v\">{v}</c>")}<c n=\"up\">{up}</c></row>";
        WriteFile("", "kid.tabledata", $"<rows>{Row(5, null, 1)}{Row(5, null, 2)}{Row(6, 1, 3)}{Row(7, 1, 1)}{Row(7, 2, 2)}</rows>");

        for (var deploy = 1; deploy <= 2; deploy++)
        {
            Deploy(deliverData: true);
            Assert.That(new[] { "k = 5 AND v IS NULL AND up = 1", "k = 5 AND v IS NULL AND up = 2", "k = 6 AND v = 1 AND up = 3", "k = 7 AND v = 1 AND up = 1", "k = 7 AND v = 2 AND up = 2", "1 = 1" }.Select(Kids),
                Is.EqualTo(new long[] { 1, 1, 1, 1, 1, 5 }), $"deploy {deploy}");
        }
    }

    // Which of the table's rows the file's row is, nothing says, so an update refuses it, as it does for any two rows of one key.
    [Test]
    public void AReferenceChanged_InOneOfTheRowsThatAreAlikeButForIt([Values("Insert", "Insert/Update", "Insert/Update/Delete")] string mergeType, [Values] bool numbered)
    {
        WriteKidAndParent(mergeType, numbered, AlikeRows);
        Deploy(deliverData: true);

        WriteFile("", "kid.tabledata", $"[{AlikeRows.Edited("\"k\":5,\"v\":1,\"up\":1", "\"k\":5,\"v\":1,\"up\":3")}]");
        var log = Deploy(expectSuccess: mergeType == "Insert", deliverData: true).Log.Where(l => l != null).ToList();

        if (mergeType != "Insert") Assert.That(log, Has.Some.Match("[Tt]wo rows of the data would change the same row of .*nkd_kid.* The refused row: k = 5, .* Name match columns that tell the rows apart, or give the table the rows of that key that the file has\\."));
        AssertTheAlikeRows();
    }

    // The delete goes by the key, and the file still has it.
    [Test]
    public void OneOfTheRowsThatAreAlike_GoneFromTheFile_StaysInTheTable_UntilItsKeyIsGone([Values] bool numbered)
    {
        WriteKidAndParent("Insert/Update/Delete", numbered, AlikeRows);
        Deploy(deliverData: true);

        static string[] Kept(DeployResult run) => [.. run.Log.Where(l => l != null && l.Contains("so it keeps them all", StringComparison.Ordinal))];
        Assert.That(Kept(Deploy(deliverData: true)), Is.Empty);

        WriteFile("", "kid.tabledata", $"[{AlikeRows.Edited("{\"k\":5,\"v\":1,\"up\":1},", "")}]");
        foreach (var whatIf in new[] { true, false })
        {
            Assert.That(Kept(Deploy(whatIf: whatIf, deliverData: true)), Has.Some.Match("nkd_kid: .*kid.tabledata' has 4 rows where k = 5, and the table has 5\\."), $"preview: {whatIf}");
            AssertTheAlikeRows();
        }

        WriteFile("", "kid.tabledata", "[{\"k\":6,\"v\":1,\"up\":3}]");
        Assert.That(Kept(Deploy(deliverData: true)), Is.Empty);
        Assert.That(new[] { Kids("k = 5"), Kids("k = 6 AND up = 3") }, Is.EqualTo(new long[] { 0, 1 }));
    }

    // One row of the file names two of the table: its values would go into both, and the reference of one of them is lost.
    [Test]
    public void ARowOfTheFile_ThatNamesTwoRowsOfTheTable_ChangesNeither([Values("Insert/Update", "Insert/Update/Delete")] string mergeType, [Values] bool numbered)
    {
        WriteKidAndParent(mergeType, numbered, "{\"k\":5,\"v\":1,\"up\":1},{\"k\":5,\"v\":1,\"up\":2},{\"k\":6,\"v\":1,\"up\":3}");
        Deploy(deliverData: true);

        WriteFile("", "kid.tabledata", "[{\"k\":5,\"v\":1,\"up\":1},{\"k\":6,\"v\":2,\"up\":3}]");
        foreach (var whatIf in new[] { true, false, false })
        {
            var warned = Deploy(whatIf: whatIf, deliverData: true).Log.Where(l => l != null && l.Contains("has 1 row where k = 5, and the table has 2", StringComparison.Ordinal)).ToList();
            Assert.That(warned, Has.One.Match("nkd_kid: .*kid.tabledata' has 1 row where k = 5, and the table has 2, which differ from each other\\."), $"preview: {whatIf}");
            Assert.That(warned, Has.Count.EqualTo(1), $"one warning for the key, also where the delivery deletes; preview: {whatIf}");
            Assert.That(new[] { Kids("k = 5 AND v = 1 AND up = 1"), Kids("k = 5 AND v = 1 AND up = 2"), Kids("1 = 1") }, Is.EqualTo(new long[] { 1, 1, 3 }), $"preview: {whatIf}");
        }

        Assert.That(Kids("k = 6 AND v = 2"), Is.EqualTo(1), "the other row is updated");

        WriteFile("", "kid.tabledata", "[{\"k\":5,\"v\":7,\"up\":1},{\"k\":6,\"v\":3,\"up\":3}]");
        var preview = Deploy(whatIf: true, deliverData: true);
        Assert.That(preview.Log.Where(l => l != null), Has.Some.Match("^WARN .*The deploy would fail\\. One row of the data would change several rows of .*nkd_kid"));
        Assert.That(preview.WouldFail(), Does.Match("^dataDelivery .*nkd_kid: One row of the data would change several rows of ").And.Not.Contains("; dataDelivery "));
        Assert.That(Deploy(expectSuccess: false, deliverData: true).Log.Where(l => l != null), Has.Some.Match("[Oo]ne row of the data would change several rows of .*nkd_kid"));

        Assert.That(new[] { Kids("k = 5 AND v = 1 AND up = 1"), Kids("k = 5 AND v = 1 AND up = 2"), Kids("k = 6 AND v = 2"), Kids("1 = 1") }, Is.EqualTo(new long[] { 1, 1, 1, 3 }));
    }

    // What MergeScriptHelper.BuildMergeScript of release 2026.12.0, the generator of its DataTongs, writes for this table, the key "*id" and one row.
    private string ScriptOfRelease2026_12_0(string mergeType)
    {
        var version = Platform == Platform.MariaDb ? Scalar("SELECT VERSION()").ToString()!.Split('.') : ["99"];
        var withoutJsonTable = Platform == Platform.MariaDb && int.Parse(version[0]) * 100 + int.Parse(version[1]) < 1006;
        var engine = withoutJsonTable ? "MySqlWithoutJsonTable" : Platform.GetBasePlatform() == Platform.MySQL ? "MySql" : Platform.ToString();
        return File.ReadAllText(Path.Join(TestContext.CurrentContext.TestDirectory, "Fixtures", "OlderReleaseMergeScripts", "2026.12.0", $"{engine}-{mergeType.Replace("/", "")}.sql")).Replace("`nkd_db`", $"`{MainDb}`");
    }

    private void DeployTheOldTable(bool unique, string characterSet = null)
    {
        WritePackageWith("", """{ "FolderPath": "After Scripts", "QuenchSlot": "After" }""", "After Scripts");
        WriteFile("Tables", "old.json", $$"""
            { {{Identity("old")}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": true }, { "Name": "a", "DataType": "VARCHAR(20)", "Nullable": true{{(characterSet == null ? "" : $", \"CharacterSet\": \"{characterSet}\"")}} }, { "Name": "v", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ {{(unique ? "{ \"Name\": \"ux_nkd_old\", \"Unique\": true, \"IndexColumns\": \"id\" }" : "")}} ] }
            """);
        Deploy();
    }

    private long Olds(string where) => Count($"SELECT COUNT(*) FROM {Table("old")} WHERE {where}");

    // Its statement for a row whose key is NULL writes into every row that has a NULL there, and a unique index allows several (not on SQL Server).
    [Test]
    public void AScriptOfAnEarlierRelease_IsRefused_WhereARowWithoutAKeyMatchesSeveralRows([Values("Insert/Update", "Insert/Update/Delete")] string mergeType, [Values] bool oneIsAsInTheData, [Values] bool unique)
    {
        if (unique && Platform == Platform.SqlServer) Assert.Ignore("A unique index of SQL Server holds one NULL.");
        DeployTheOldTable(unique);
        Exec($"INSERT INTO {Table("old")} (id, a, v) VALUES (NULL, {(oneIsAsInTheData ? "'file', 100" : "'mine A', 1")}), (NULL, 'mine B', 2)");
        WriteFile("After Scripts", "Populate old [ALWAYS].sql", ScriptOfRelease2026_12_0(mergeType));

        const string several = "has 1 row where id is NULL, and the table has 2, which differ from each other. The script would write that row's values into each of them.";
        var preview = Deploy(whatIf: true);
        Assert.That(preview.Log.Where(l => l != null), Has.Some.Match($"^WARN .*The deploy would fail\\. .*{several}"));
        Assert.That(preview.WouldFail(), Does.Contain(several));
        Assert.That(Deploy(expectSuccess: false).Log.Where(l => l != null), Has.Some.Contains(several));
        Assert.That(new[] { Olds(oneIsAsInTheData ? "a = 'file' AND v = 100" : "a = 'mine A' AND v = 1"), Olds("a = 'mine B' AND v = 2"), Olds("1 = 1") }, Is.EqualTo(new long[] { 1, 1, 2 }));

        // PostgreSQL has MERGE from 15 on, and 17 refuses this script's delete for any row.
        if (Platform == Platform.PostgreSQL && (mergeType.EndsWith("Delete", StringComparison.Ordinal) || Count("SELECT current_setting('server_version_num')::int / 10000") < 15)) return;
        Exec($"DELETE FROM {Table("old")} WHERE a = 'mine B'");
        Deploy();
        Assert.That(new[] { Olds("id IS NULL AND a = 'file' AND v = 100"), Olds("1 = 1") }, Is.EqualTo(new long[] { 1, 1 }));
    }

    [Test]
    public void AScriptOfAnEarlierRelease_WithACharacterTheColumnLacks_IsRefused([Values("Insert/Update", "Insert/Update/Delete")] string mergeType)
    {
        if (Platform.GetBasePlatform() == Platform.PostgreSQL) Assert.Ignore("A PostgreSQL column holds what its database does, and the server refuses any other character.");
        DeployTheOldTable(unique: false, Platform.GetBasePlatform() == Platform.MySQL ? "latin1" : null);
        WriteFile("After Scripts", "Populate old [ALWAYS].sql", ScriptOfRelease2026_12_0(mergeType).Edited("file", "fil\u0435"));

        const string said = "has a character in column a of the row where id is NULL that the column's ";
        Assert.That(Deploy(whatIf: true).WouldFail(), Does.Contain(said));
        Assert.That(string.Join("\n", Deploy(expectSuccess: false).Log), Does.Contain(said));
        Assert.That(Olds("1 = 1"), Is.Zero);
    }

    // With the key "*id,v" that release compares v with = beside it.
    [Test]
    public void AScriptOfAnEarlierRelease_IsRefused_WhereOneOfTwoKeyColumnsIsNull()
    {
        if (Platform.GetBasePlatform() != Platform.MySQL) Assert.Ignore("The other engines' scripts compare both columns in one form.");
        DeployTheOldTable(unique: false);
        Exec($"INSERT INTO {Table("old")} (id, a, v) VALUES (NULL, 'mine A', 100), (NULL, 'mine B', 100), (NULL, 'mine C', 1)");
        WriteFile("After Scripts", "Populate old [ALWAYS].sql", ScriptOfRelease2026_12_0("Insert/Update").Edited("AND Target.`id` <=> jt.`id`", "AND Target.`id` <=> jt.`id` AND Target.`v` = jt.`v`"));

        Assert.That(Deploy(expectSuccess: false).Log.Where(l => l != null), Has.Some.Match("has 1 row where .*, and the table has 2, which differ from each other"));
        Assert.That(new[] { Olds("a LIKE 'mine%'"), Olds("1 = 1") }, Is.EqualTo(new long[] { 3, 3 }));

        Exec($"DELETE FROM {Table("old")} WHERE a = 'mine B'");
        Deploy();
        Assert.That(new[] { Olds("a = 'file' AND v = 100"), Olds("a = 'mine C' AND v = 1"), Olds("1 = 1") }, Is.EqualTo(new long[] { 1, 1, 2 }));
    }

    // Which of them is meant makes no difference, so they are updated together, as before.
    [Test]
    public void ARowOfTheFile_ThatNamesTwoRowsThatAreTheSame_ChangesBoth([Values("Insert/Update", "Insert/Update/Delete")] string mergeType, [Values] bool numbered)
    {
        WriteKidAndParent(mergeType, numbered, "{\"k\":5,\"v\":1,\"up\":1},{\"k\":5,\"v\":1,\"up\":1},{\"k\":6,\"v\":null,\"up\":null},{\"k\":6,\"v\":null,\"up\":null}");
        Deploy(deliverData: true);

        WriteFile("", "kid.tabledata", "[{\"k\":5,\"v\":7,\"up\":2},{\"k\":6,\"v\":7,\"up\":null}]");
        foreach (var whatIf in new[] { true, false })
            Assert.That(Deploy(whatIf: whatIf, deliverData: true).Log.Where(l => l != null && l.Contains("differ from each other", StringComparison.Ordinal)), Is.Empty, $"preview: {whatIf}");

        Assert.That(new[] { Kids("k = 5 AND v = 7 AND up = 2"), Kids("k = 6 AND v = 7 AND up IS NULL"), Kids("1 = 1") }, Is.EqualTo(new long[] { 2, 2, 4 }));
    }

    // NULL in one of them, and nothing else, tells them apart as well.
    [Test]
    public void ARowOfTheFile_ThatNamesTwoRows_OneOfThemWithANull_ChangesNeither()
    {
        WriteKidAndParent("Insert/Update", false, "{\"k\":5,\"v\":null,\"up\":1},{\"k\":5,\"v\":2,\"up\":1}");
        Deploy(deliverData: true);

        WriteFile("", "kid.tabledata", "[{\"k\":5,\"v\":2,\"up\":1}]");
        Deploy(deliverData: true);

        Assert.That(new[] { Kids("k = 5 AND v IS NULL"), Kids("k = 5 AND v = 2") }, Is.EqualTo(new long[] { 1, 1 }));
    }

    // The first and the last row are in different parts of the script where the server reads it in parts.
    [Test]
    public void ARowOfASharedKey_GoneFromTheData_StaysInTheTable_AndIsWarnedOf([Values] bool byScript, [Values(0, 60)] int others)
    {
        DeployTheTable();
        const string first = "{\"id\":5,\"w\":50,\"x\":5}", last = "{\"id\":5,\"w\":52,\"x\":7}";
        var kept = $"has 2 rows where id = 5, and the table has 3. The {(byScript ? "script" : "delivery")} deletes by the match columns, so it keeps them all. Add the column that tells such rows apart to " +
                   (byScript ? "KeyColumns of the table in the DataTongs settings, and generate the script again." : "MatchColumns.");
        string[] Warned(string rows, bool whatIf = false) =>
            [.. Deliver(byScript, "Insert/Update/Delete", "id", rows, whatIf: whatIf).Log.Where(l => l != null && l.Contains("so it keeps them all", StringComparison.Ordinal))];

        for (var deploy = 1; deploy <= 2; deploy++)
            Assert.That(Warned(Among(others, first, "{\"id\":5,\"w\":51,\"x\":6}", last)), Is.Empty, $"deploy {deploy}");
        foreach (var whatIf in new[] { true, false })
            Assert.That(Warned(Among(others, first, last), whatIf), Has.Length.EqualTo(1).And.All.Contains(kept), $"preview: {whatIf}");

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE id = 5"), Is.EqualTo(3));
    }

    // A script that only adds and deletes compares a key that can be NULL in a spelling of its own.
    [Test]
    public void AScriptThatDoesNotUpdate_WarnsOfTheRowsItKeeps([Values("id", "id,w")] string key, [Values] bool deletes, [Values] bool indexed)
    {
        _uniqueW = false;
        _asDataTongsWritesIt = true;
        DeployTheTable(indexed ? IndexOnTheKey : "");
        Exec($"INSERT INTO {Table("t")} (id, w, x) VALUES (5, 50, 1), (5, 50, 2)");

        foreach (var whatIf in new[] { true, false })
        {
            var warned = Deliver(byScript: true, deletes ? "Insert/Delete" : "Insert", key, "[{\"id\":5,\"w\":50,\"x\":1}]", whatIf: whatIf, index: indexed ? IndexOnTheKey : "")
                .Log.Where(l => l != null && l.Contains("so it keeps them all", StringComparison.Ordinal)).ToList();
            if (deletes) Assert.That(warned, Has.Count.EqualTo(1).And.All.Match("has 1 row where .*id = 5.*and the table has 2"), $"preview: {whatIf}");
            else Assert.That(warned, Is.Empty, $"preview: {whatIf}");
        }
        Assert.That(new[] { "id = 5 AND w = 50", "1 = 1" }.Select(w => Count($"SELECT COUNT(*) FROM {Table("t")} WHERE {w}")), Is.EqualTo(new long[] { 2, deletes ? 2 : 6 }));
    }

    // A chain a <- b <- c whose rows leave the files together. By name each table comes before or after the one it references, and that is the order of the deletes.
    [Test]
    public void RowsThatReferenceEachOther_GoneFromTheFiles_AreDeletedInOneDeploy([Values] bool required, [Values] bool parentsFirst)
    {
        WritePackage("");
        string[] names = parentsFirst ? ["kid", "leaf", "t"] : ["t", "leaf", "kid"];
        for (var i = 0; i < 3; i++)
            WriteFile("Tables", $"{names[i]}.json", $$"""
                { {{Identity(names[i])}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }{{(i == 0 ? "" : $$""", { "Name": "up", "DataType": "INT", "Nullable": {{(required ? "false" : "true")}} }""")}} ],
                  "Indexes": [ { "Name": "{{PrimaryKey(names[i])}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
                  "ForeignKeys": [ {{(i == 0 ? "" : $$"""{ "Name": "fk_nkd_chain{{i}}", "Columns": "up", {{Related.Replace("nkd_t", $"nkd_{names[i - 1]}")}}, "RelatedColumns": "id" }""")}} ],
                  "DataDelivery": { "ContentFile": "{{names[i]}}.tabledata", "MergeType": "Insert/Update/Delete", "MatchColumns": "id" } }
                """);
        void Files(params int[] rows)
        {
            for (var i = 0; i < 3; i++) WriteFile("", $"{names[i]}.tabledata", $"[{string.Join(",", rows.Select(r => i == 0 ? $"{{\"id\":{r}}}" : $"{{\"id\":{r},\"up\":{r}}}"))}]");
        }

        try
        {
            Files(1, 2);
            Deploy(deliverData: true);
            Files(2, 3);
            Assert.That(Deploy(whatIf: true, deliverData: true).WouldFail(), Is.Empty, "the preview");
            Deploy(deliverData: true);

            foreach (var name in names)
                Assert.That(new[] { "id = 2", "id = 3", "1 = 1" }.Select(w => Count($"SELECT COUNT(*) FROM {Table(name)} WHERE {w}")), Is.EqualTo(new long[] { 1, 1, 2 }), name);
        }
        finally
        {
            foreach (var name in names.Reverse()) Exec(DropSql(name));
        }
    }

    private void WriteTwoTablesWithANullableReference()
    {
        WritePackage("");
        foreach (var (name, up) in new[] { ("t", ""), ("kid", ", { \"Name\": \"up\", \"DataType\": \"INT\", \"Nullable\": true }") })
            WriteFile("Tables", $"{name}.json", $$"""
                { {{Identity(name)}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }{{up}} ],
                  "Indexes": [ { "Name": "{{PrimaryKey(name)}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
                  "ForeignKeys": [ {{(up == "" ? "" : $$"""{ "Name": "fk_nkd_up", "Columns": "up", {{Related}}, "RelatedColumns": "id" }""")}} ],
                  "DataDelivery": { "ContentFile": "{{name}}.tabledata", "MergeType": "Insert/Update/Delete", "MatchColumns": "id" } }
                """);
        WriteFile("", "t.tabledata", "[{\"id\":1},{\"id\":2}]");
    }

    // The references are filled in a second pass, and the first one leaves those of the rows that are there as they are. Cleared
    // and not filled again, they would be lost, and nothing would stop the delete of the row they name.
    [Test]
    public void TheReferencesOfStoredRows_AreKept_WhereTheirDeliveryIsRefused([Values] bool rowIsGone, [Values(0, 60)] int others)
    {
        WriteTwoTablesWithANullableReference();
        string Kids(int up) => "[" + string.Join(",", Enumerable.Range(1000, others).Select(n => $"{{\"id\":{n},\"up\":2}}").Prepend($"{{\"id\":2,\"up\":{up}}}").Prepend("{\"id\":1,\"up\":1}")) + "]";
        WriteFile("", "kid.tabledata", Kids(2));
        Deploy(deliverData: true);

        if (rowIsGone) WriteFile("", "t.tabledata", "[{\"id\":2}]");
        else WriteFile("", "kid.tabledata", Kids(9));
        for (var deploy = 1; deploy <= 2; deploy++)
        {
            Deploy(expectSuccess: false, deliverData: true);

            Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE id IN (1, 2)"), Is.EqualTo(2), $"the referenced rows, deploy {deploy}");
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("kid")} WHERE (id = 1 AND up = 1) OR (id > 1 AND up = 2)"), Is.EqualTo(2 + others), $"the references, deploy {deploy}");
        }
    }

    // Another table still references the row, so it stays, and the log says what was stored.
    [Test]
    public void ARowThatIsStillReferenced_IsNotDeleted_AndTheOthersAreStored()
    {
        WriteTwoTablesWithANullableReference();
        WriteFile("", "kid.tabledata", "[{\"id\":1,\"up\":1}]");
        Deploy(deliverData: true);
        Exec($"CREATE TABLE {Table("leaf")} (up INT, CONSTRAINT fk_nkd_leaf FOREIGN KEY (up) REFERENCES {Table("t")} (id))");
        Exec($"INSERT INTO {Table("leaf")} VALUES (1)");

        WriteFile("", "t.tabledata", "[{\"id\":2},{\"id\":3}]");
        WriteFile("", "kid.tabledata", "[]");
        Assert.That(Deploy(whatIf: true, deliverData: true).WouldFail(), Does.Match("dataDelivery .*nkd_t: .*still references"), "a table the package does not have references it");
        var log = Deploy(expectSuccess: false, deliverData: true).Log.Where(l => l != null).ToList();

        Assert.That(log, Has.Some.Match("(?s)Error deleting from .*nkd_t: .*[^.]\\. The rows of t\\.tabledata are stored; none that the file does not have was deleted\\."));
        Assert.That(new[] { "id = 1", "id = 3", "1 = 1" }.Select(w => Count($"SELECT COUNT(*) FROM {Table("t")} WHERE {w}")), Is.EqualTo(new long[] { 1, 1, 3 }));
        Assert.That(Kids("1 = 1"), Is.Zero);
    }

    // t holds (1, 1), (2, 2) and (3, 3); kid holds (1, up 1), (2, up 2) and (3, no reference). The file of t then lacks row 1.
    // The deploy is the judge of every case: the preview has to say that it fails where it does, and nothing where it does not.
    [TestCase("the referencing row stays as it is", "{\"id\":1,\"up\":1},{\"id\":2,\"up\":2},{\"id\":3,\"up\":null}", true)]
    [TestCase("the referencing row leaves with it", "{\"id\":2,\"up\":2},{\"id\":3,\"up\":null}", false)]
    [TestCase("the reference moves to another row", "{\"id\":1,\"up\":2},{\"id\":2,\"up\":2},{\"id\":3,\"up\":null}", false)]
    [TestCase("the reference is taken off", "{\"id\":1,\"up\":null},{\"id\":2,\"up\":2},{\"id\":3,\"up\":null}", false)]
    [TestCase("another row takes the reference", "{\"id\":1,\"up\":2},{\"id\":2,\"up\":1},{\"id\":3,\"up\":null}", true)]
    [TestCase("a new row has the reference", "{\"id\":2,\"up\":2},{\"id\":3,\"up\":null},{\"id\":4,\"up\":1}", true)]
    [TestCase("the file does not deliver the reference", "{\"id\":1},{\"id\":2},{\"id\":3}", true)]
    [TestCase("only inserted: the stored reference stays", "{\"id\":1,\"up\":2},{\"id\":2,\"up\":2},{\"id\":3,\"up\":null}", true, "Insert")]
    [TestCase("updated and not deleted: the row that left the file stays", "{\"id\":2,\"up\":2},{\"id\":3,\"up\":null}", true, "Insert/Update")]
    [TestCase("updated and not deleted: the reference moves to another row", "{\"id\":1,\"up\":2},{\"id\":2,\"up\":2},{\"id\":3,\"up\":null}", false, "Insert/Update")]
    [TestCase("updated and not deleted: the reference is taken off", "{\"id\":1,\"up\":null},{\"id\":2,\"up\":2},{\"id\":3,\"up\":null}", false, "Insert/Update")]
    [TestCase("the filter keeps the referenced row", "{\"id\":1,\"up\":1},{\"id\":2,\"up\":2},{\"id\":3,\"up\":null}", false, "Insert/Update/Delete", "n > 1")]
    [TestCase("the filter keeps the referencing row", "{\"id\":2,\"up\":2},{\"id\":3,\"up\":null}", true, "Insert/Update/Delete", null, "id > 1")]
    public void ThePreviewSays_ThatAReferencingRowStopsADelete(string what, string kids, bool stops, string kidMergeType = "Insert/Update/Delete", string filter = null, string kidFilter = null)
    {
        WritePackage("");
        foreach (var (name, other, mergeType, kept) in new[] { ("t", "n", "Insert/Update/Delete", filter), ("kid", "up", kidMergeType, kidFilter) })
            WriteFile("Tables", $"{name}.json", $$"""
                { {{Identity(name)}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "{{other}}", "DataType": "INT", "Nullable": true } ],
                  "Indexes": [ { "Name": "{{PrimaryKey(name)}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
                  "ForeignKeys": [ {{(name == "t" ? "" : $$"""{ "Name": "fk_nkd_up", "Columns": "up", {{Related}}, "RelatedColumns": "id" }""")}} ],
                  "DataDelivery": { "ContentFile": "{{name}}.tabledata", "MergeType": "{{mergeType}}", "MatchColumns": "id"{{(kept == null ? "" : $", \"MergeFilter\": \"{kept}\"")}} } }
                """);
        WriteFile("", "t.tabledata", "[{\"id\":1,\"n\":1},{\"id\":2,\"n\":2},{\"id\":3,\"n\":3}]");
        WriteFile("", "kid.tabledata", "[{\"id\":1,\"up\":1},{\"id\":2,\"up\":2},{\"id\":3,\"up\":null}]");
        Deploy(deliverData: true);
        WriteFile("", "t.tabledata", "[{\"id\":2,\"n\":2},{\"id\":3,\"n\":3}]");
        WriteFile("", "kid.tabledata", $"[{kids}]");

        AssertThePreviewSaysWhatTheDeployDoes(what, stops);
    }

    // The tables of a run in the order of their names, which decides which of them is delivered first.
    private void WriteReferencing(string name, string up, bool nullable, string mergeType, string references = "t") =>
        WriteFile("Tables", $"{name}.json", $$"""
            { {{Identity(name)}}, "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "{{up}}", "DataType": "INT", "Nullable": {{(nullable ? "true" : "false")}} } ],
              "Indexes": [ { "Name": "{{PrimaryKey(name)}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "ForeignKeys": [ {{(references == null ? "" : $$"""{ "Name": "fk_nkd_{{name}}", "Columns": "{{up}}", {{Related.Replace("nkd_t", $"nkd_{references}")}}, "RelatedColumns": "id" }""")}} ],
              "DataDelivery": { "ContentFile": "{{name}}.tabledata", "MergeType": "{{mergeType}}", "MatchColumns": "id" } }
            """);

    private static string FileOf(params (int Id, int? Value)[] rows) => $"[{string.Join(",", rows.Select(r => $"{{\"id\":{r.Id},\"n\":{r.Value?.ToString(CultureInfo.InvariantCulture) ?? "null"}}}"))}]";

    [Test]
    public void ARowIsDeleted_WhereARequiredReferenceMovesOffIt([Values("Insert/Update", "Insert/Update/Delete")] string mergeType, [Values] bool moves)
    {
        WritePackage("");
        WriteReferencing("t", "n", true, "Insert/Update/Delete", references: null);
        WriteReferencing("kid", "n", false, "Insert/Update");
        WriteFile("", "t.tabledata", FileOf((1, 1), (2, 2)));
        WriteFile("", "kid.tabledata", FileOf((1, 1), (2, 2)));
        Deploy(deliverData: true);
        WriteReferencing("kid", "n", false, mergeType);
        WriteFile("", "t.tabledata", FileOf((2, 2)));
        WriteFile("", "kid.tabledata", FileOf((1, moves ? 2 : 1), (2, 2)));

        AssertThePreviewSaysWhatTheDeployDoes(mergeType, stops: !moves);

        Assert.That(new[] { "id = 1", "id = 2" }.Select(w => Count($"SELECT COUNT(*) FROM {Table("t")} WHERE {w}")), Is.EqualTo(new long[] { moves ? 0 : 1, 1 }));
        Assert.That(Kids("id = 1 AND n = " + (moves ? 2 : 1)), Is.EqualTo(1));
    }

    [Test]
    public void ARowIsDeleted_WhereARowOfItsOwnTableMovesItsReferenceOffIt([Values("moves", "is taken off", "stays")] string reference)
    {
        WritePackage("");
        WriteReferencing("t", "n", true, "Insert/Update/Delete");
        WriteFile("", "t.tabledata", FileOf((1, null), (2, null), (3, 1)));
        Deploy(deliverData: true);
        WriteFile("", "t.tabledata", FileOf((2, null), (3, reference switch { "moves" => 2, "stays" => 1, _ => null })));

        AssertThePreviewSaysWhatTheDeployDoes(reference, stops: reference == "stays");

        Assert.That(new[] { "id = 1", "id = 3 AND n = 2", "id = 3 AND n IS NULL" }.Select(w => Count($"SELECT COUNT(*) FROM {Table("t")} WHERE {w}")), Is.EqualTo(new long[] { reference == "stays" ? 1 : 0, reference == "moves" ? 1 : 0, reference == "is taken off" ? 1 : 0 }));
    }

    // The rows of t that leave reference each other, and nothing else does. What each row's triggers see is what the other engines do:
    // one delete. Only a row that references itself, or one of a cycle, has to let go first on MySQL and MariaDB.
    [TestCase("a chain, parents first", "1-,2-1,3-2,4-", 0)]
    [TestCase("a chain, children first", "3-,2-3,1-2,4-", 0)]
    [TestCase("a tree", "1-,2-1,3-1,5-2,6-2,7-5,4-", 0)]
    [TestCase("under a row that stays", "4-,1-4,2-1,3-2", 0)]
    [TestCase("a row that references itself", "1-1,2-1,4-", 1)]
    [TestCase("a cycle", "1-2,2-1,4-", 2)]
    public void RowsOfOneTableThatReferenceEachOther_AreDeletedTogether(string what, string rows, int letGo)
    {
        var stored = rows.Split(',').Select(r => r.Split('-')).Select(r => (Id: int.Parse(r[0], CultureInfo.InvariantCulture), Value: r[1] == "" ? (int?)null : int.Parse(r[1], CultureInfo.InvariantCulture))).ToArray();
        WritePackage("");
        WriteReferencing("t", "n", true, "Insert/Update/Delete");
        WriteFile("", "t.tabledata", FileOf(stored));
        Deploy(deliverData: true);
        LogWhatTriggersSee();
        WriteFile("", "t.tabledata", FileOf((4, null)));

        AssertThePreviewSaysWhatTheDeployDoes(what, stops: false);

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.EqualTo(1));
        Assert.That(new[] { "D", "U" }.Select(w => Count($"SELECT COUNT(*) FROM {Table("log")} WHERE what = '{w}'")),
            Is.EqualTo(new long[] { stored.Length - 1, Platform.GetBasePlatform() == Platform.MySQL ? letGo : 0 }), "deletes and updates the triggers saw");
    }

    // The first pass leaves the reference NULL and the second writes it. Only a row that is new has it NULL when the second fails.
    [Test]
    public void AReferenceToNoRow_SaysThatRowsAreStoredWithoutIt_OnlyWhereOneWasAdded([Values] bool adds)
    {
        WritePackage("");
        WriteReferencing("t", "n", true, "Insert/Update", references: "kid");
        WriteReferencing("kid", "n", true, "Insert/Update");
        WriteFile("", "kid.tabledata", FileOf((1, 1)));
        WriteFile("", "t.tabledata", FileOf((1, null), (2, 1)));
        try
        {
            Deploy(deliverData: true);
            WriteFile("", "t.tabledata", adds ? FileOf((1, null), (2, 1), (3, 99)) : FileOf((1, null), (2, 99)));

            var said = Deploy(expectSuccess: false, deliverData: true).Log.Where(l => l != null && l.Contains("Error in pass 2 for", StringComparison.Ordinal)).ToList();

            Assert.That(said, Is.Not.Empty);
            Assert.That(said, adds ? Has.All.Contains("The rows pass 1 added are in the table, with n still NULL.") : Has.None.Contains("still NULL"));
            Assert.That(new[] { "id = 2 AND n = 1", "id = 3 AND n IS NULL" }.Select(w => Count($"SELECT COUNT(*) FROM {Table("t")} WHERE {w}")), Is.EqualTo(new long[] { 1, adds ? 1 : 0 }));
        }
        finally
        {
            // Two tables that reference each other are dropped only without one of the references.
            Exec($"ALTER TABLE {Table("t")} DROP {(Platform.GetBasePlatform() == Platform.MySQL ? "FOREIGN KEY" : "CONSTRAINT")} fk_nkd_t");
        }
    }

    // DataTongs writes no offset for such a column, so this is one that was written into the script. It is read with the source's type.
    [Test]
    public void AScript_WithAnOffsetForATimeWithoutAZone_IsRefusedWhereTheServerWouldLeaveItOut([Values("Insert", "Insert/Update", "Insert/Update/Delete")] string mergeType, [Values("Json", "Xml")] string encoding)
    {
        var isMySql = Platform.GetBasePlatform() == Platform.MySQL;
        foreach (var type in Platform.GetBasePlatform() switch { Platform.SqlServer => ["DATETIME2(0)"], Platform.PostgreSQL => ["TIMESTAMP(0)"], _ => new[] { "DATETIME", "TIMESTAMP" } })
        {
            DropTables();
            WriteTimes(type);
            Deploy();
            // DataTongs writes the data as a token unless it is told not to. It has none for Xml on MySQL.
            var script = ScriptOfTimes(mergeType, encoding, asToken: mergeType == "Insert/Update/Delete" && !(isMySql && encoding == "Xml"));

            var refused = !(encoding == "Xml" && Platform == Platform.SqlServer) && !(Platform == Platform.MySQL && Count("SELECT SUBSTRING_INDEX(VERSION(), '.', 1) * 10000 + SUBSTRING_INDEX(SUBSTRING_INDEX(VERSION(), '.', 2), '.', -1) * 100 + SUBSTRING_INDEX(SUBSTRING_INDEX(SUBSTRING_INDEX(VERSION(), '.', 3), '.', -1), '-', 1)") >= 80019);
            foreach (var whatIf in new[] { true, false })
            {
                var log = string.Join("\n", RunTimes(script, encoding, "+01:00", expectSuccess: !refused, whatIf).Log);
                Assert.That(log, refused ? Does.Contain("has a time with an offset in column 'at', in row 1. The script reads it as a type that holds no time zone, and this server would leave out the offset of '2026-12-31T10:00:00+01:00'. Take the offset off the value. No row was changed.")
                    : Does.Not.Contain("has a time with an offset"), $"{type}, preview: {whatIf}");
            }
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.EqualTo(refused ? 0 : 1), type);
            if (refused) RunTimes(script, encoding, "+00:00");
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE at = '2026-12-31T{(refused ? "10" : "09")}:00:00'"), Is.EqualTo(1), type);
        }
    }

    // The time is stored without the zone that says it is in UTC, on every server, also where a strict one would refuse the value in a script.
    [Test]
    public void AScript_WithATimeInUtcForATimeWithoutAZone_StoresTheTime([Values("Z", "+00:00")] string zone)
    {
        WriteTimes(Platform.GetBasePlatform() switch { Platform.SqlServer => "DATETIME2(0)", Platform.PostgreSQL => "TIMESTAMP(0)", _ => "DATETIME" });
        Deploy();
        var script = ScriptOfTimes("Insert/Update", "Json");

        Assert.That(RunTimes(script, "Json", zone, whatIf: true).WouldFail(), Is.Empty);
        RunTimes(script, "Json", zone);
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE at = '2026-12-31T10:00:00'"), Is.EqualTo(1));
    }

    protected void WriteTimes(string type)
    {
        WritePackageWith(""", "ScriptTokens": { "t.tabledata": "<*File*>t.tabledata" } """, """{ "FolderPath": "After Scripts", "QuenchSlot": "After" }""", "After Scripts");
        WriteFile("", "t.tabledata", "[]");
        WriteFile("Tables", "t.json", $$"""
            { {{Identity("t")}}, "Columns": [ { "Name": "code", "DataType": "INT", "Nullable": false }, { "Name": "at", "DataType": "{{type}}", "Nullable": true } ],
              "Indexes": [ { "Name": "{{PrimaryKey("t")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "code" } ] }
            """);
    }

    /// <summary>As DataTongs writes it from the table as it is now.</summary>
    protected string ScriptOfTimes(string mergeType, string encoding, bool asToken = false, bool disableRules = false, string value = "2026-12-31T10:00:00")
    {
        using var cmd = Connection.CreateCommand();
        var postgreSql = Platform.GetBasePlatform() == Platform.PostgreSQL ? (int)Count("SELECT current_setting('server_version_num')::int / 10000") : 0;
        return MergeScriptHelper.BuildMergeScript(Platform, cmd, SchemaOrDb, Prefix + "t", RowsOfTimes(encoding, value),
            "code", mergeUpdate: mergeType != "Insert", mergeDelete: mergeType.EndsWith("Delete"), disableTriggers: false, tokenizeScripts: asToken, mergeFilter: null, disableRules: disableRules, pgServerVersionNum: postgreSql, mySqlServerVersionNum: Platform.GetBasePlatform() == Platform.MySQL ? ServerVersionNum : 0, contentEncoding: encoding, contentFileToken: "t.tabledata");
    }

    /// <summary>The same table, which the delivery of a content file fills.</summary>
    protected void WriteTimesToDeliver(string type, string value)
    {
        WriteTimes(type);
        WriteFile("Tables", "t.json", $$"""
            { {{Identity("t")}}, "Columns": [ { "Name": "code", "DataType": "INT", "Nullable": false }, { "Name": "at", "DataType": "{{type}}", "Nullable": true } ],
              "Indexes": [ { "Name": "{{PrimaryKey("t")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "code" } ],
              "DataDelivery": { "ContentFile": "t.tabledata", "MergeType": "Insert/Update" } }
            """);
        WriteFile("", "t.tabledata", RowsOfTimes("Json", value));
    }

    private static string RowsOfTimes(string encoding, string time) => encoding == "Json" ? $"[{{\"code\":1,\"at\":\"{time}\"}}]" : $"<rows><row><c n=\"code\">1</c><c n=\"at\">{time}</c></row></rows>";

    /// <summary>Runs the script with the zone at the end of its time, wherever the script holds its data.</summary>
    protected DeployResult RunTimes(string script, string encoding, string zone, bool expectSuccess = true, bool whatIf = false)
    {
        WriteFile("", "t.tabledata", RowsOfTimes(encoding, "2026-12-31T10:00:00" + zone));
        return RunScript(script.Contains("{{t.tabledata}}") ? script : script.Edited("2026-12-31T10:00:00", "2026-12-31T10:00:00" + zone), expectSuccess, whatIf);
    }

    protected DeployResult RunScript(string script, bool expectSuccess = true, bool whatIf = false)
    {
        WriteFile("After Scripts", "Populate t [ALWAYS].sql", script);
        return Deploy(expectSuccess: expectSuccess, whatIf: whatIf);
    }

    // DataTongs wrote the script where the column holds every character. Here it does not, and the server stores another one in silence.
    [Test]
    public void AScript_WithACharacterTheTargetsColumnLacks_IsRefused([Values("Insert", "Insert/Update")] string mergeType, [Values("Json", "Xml")] string encoding, [Values] bool inTheKey)
    {
        if (Platform.GetBasePlatform() == Platform.PostgreSQL) Assert.Ignore("A PostgreSQL column holds what its database does, and the server refuses any other character.");
        var isMySql = Platform.GetBasePlatform() == Platform.MySQL;
        void Write(bool wide) => WriteFile("Tables", "t.json", $$"""
            { {{Identity("t")}}, "Columns": [ { "Name": "code", "DataType": "VARCHAR(20)", "Nullable": false }, { "Name": "s", "DataType": "{{(wide && !isMySql ? "NVARCHAR" : "VARCHAR")}}(20)", "Nullable": true{{(isMySql && !wide ? ", \"CharacterSet\": \"latin1\"" : "")}} } ],
              "Indexes": [ { "Name": "{{PrimaryKey("t")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "code" } ] }
            """.Edited("\"DataType\": \"VARCHAR(20)\", \"Nullable\": false", isMySql ? $"\"DataType\": \"VARCHAR(20)\", \"Nullable\": false, \"CharacterSet\": \"{(wide ? "utf8mb4" : "latin1")}\"" : $"\"DataType\": \"{(wide ? "NVARCHAR" : "VARCHAR")}(20)\", \"Nullable\": false"));
        string Rows(params (string Code, string Text)[] rows) => encoding == "Json"
            ? $"[{string.Join(",", rows.Select(r => $"{{\"code\":\"{r.Code}\",\"s\":\"{r.Text}\"}}"))}]"
            : $"<rows>{string.Concat(rows.Select(r => $"<row><c n=\"code\">{r.Code}</c><c n=\"s\">{r.Text}</c></row>"))}</rows>";
        DeployResult Run(string script, bool expectSuccess = true, bool whatIf = false)
        {
            WriteFile("After Scripts", "Populate t [ALWAYS].sql", script);
            return Deploy(expectSuccess: expectSuccess, whatIf: whatIf);
        }
        WritePackageWith("", """{ "FolderPath": "After Scripts", "QuenchSlot": "After" }""", "After Scripts");
        Write(wide: true);
        Deploy();
        string Script(params (string Code, string Text)[] rows)
        {
            using var cmd = Connection.CreateCommand();
            return MergeScriptHelper.BuildMergeScript(Platform, cmd, SchemaOrDb, Prefix + "t", Rows(rows), "code", mergeUpdate: mergeType == "Insert/Update", mergeDelete: false, disableTriggers: false, tokenizeScripts: false,
                mergeFilter: null, mySqlServerVersionNum: isMySql ? ServerVersionNum : 0, contentEncoding: encoding, contentFileToken: "t.tabledata");
        }
        var fits = Script(("a", "caf\u00e9"), ("b", "x"));
        var lacks = inTheKey ? Script(("a", "caf\u00e9"), ("\u041f", "x")) : Script(("a", "caf\u00e9"), ("b", "\u041f\u0440\u0438"));
        DropTables();
        Write(wide: false);

        Assert.That(Run(fits, whatIf: true).WouldFail(), Is.Empty);
        Run(fits);
        Exec($"DELETE FROM {Table("t")} WHERE code = 'b'");
        var column = inTheKey ? "code" : "s";
        var said = $"has a character in column {column} of the row where code = {(inTheKey ? "\u041f" : "b")} that the column's {(isMySql ? "character set" : "code page")} does not have, and it would be stored as another one.";
        Assert.That(Run(lacks, whatIf: true).Log, Has.Some.Match($"WARN .*The deploy would fail\\. .*{said.Replace(".", "\\.")}"));
        Assert.That(string.Join("\n", Run(lacks, expectSuccess: false).Log), Does.Contain(said));
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.EqualTo(1), "no row was added");

        // A row that is there is left alone by a script that only adds.
        if (mergeType != "Insert" || inTheKey) return;
        Exec($"INSERT INTO {Table("t")} (code, s) VALUES ('b', 'mine')");
        Assert.That(Run(lacks, whatIf: true).WouldFail(), Is.Empty);
        Run(lacks);
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE code = 'b' AND s = 'mine'"), Is.EqualTo(1));
    }

    // Each row's key is asked for, and SQL Server takes 2,100 parameters in a query.
    [Test]
    public void AScript_WithSuchACharacterInManyRowsOfAWideKey_LeavesTheRowsThatAreThere()
    {
        if (Platform.GetBasePlatform() == Platform.PostgreSQL) Assert.Ignore("A PostgreSQL column holds what its database does, and the server refuses any other character.");
        var isMySql = Platform.GetBasePlatform() == Platform.MySQL;
        var keys = Enumerable.Range(1, 12).Select(n => $"k{n}").ToList();
        WritePackageWith("", """{ "FolderPath": "After Scripts", "QuenchSlot": "After" }""", "After Scripts");
        WriteFile("Tables", "t.json", $$"""
            { {{Identity("t")}}, "Columns": [ {{string.Join(", ", keys.Select(k => $"{{ \"Name\": \"{k}\", \"DataType\": \"INT\", \"Nullable\": false }}"))}},
                { "Name": "s", "DataType": "VARCHAR(20)", "Nullable": true{{(isMySql ? ", \"CharacterSet\": \"latin1\"" : "")}} } ],
              "Indexes": [ { "Name": "{{PrimaryKey("t")}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "{{string.Join(",", keys)}}" } ] }
            """);
        Deploy();
        for (var n = 0; n < 250; n++) Exec($"INSERT INTO {Table("t")} ({string.Join(", ", keys)}, s) VALUES ({string.Join(", ", keys.Select(_ => n))}, 'mine')");
        using (var cmd = Connection.CreateCommand())
            WriteFile("After Scripts", "Populate t [ALWAYS].sql", MergeScriptHelper.BuildMergeScript(Platform, cmd, SchemaOrDb, Prefix + "t",
                $"[{string.Join(",", Enumerable.Range(0, 250).Select(n => $"{{{string.Join(",", keys.Select(k => $"\"{k}\":{n}"))},\"s\":\"\u041f\"}}"))}]", string.Join(",", keys),
                mergeUpdate: false, mergeDelete: false, disableTriggers: false, tokenizeScripts: false, mergeFilter: null, mySqlServerVersionNum: isMySql ? ServerVersionNum : 0, contentFileToken: "t.tabledata"));

        Deploy();

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE s = 'mine'"), Is.EqualTo(250));
    }

    // A script deletes them in the same order.
    [Test]
    public void AScript_DeletesRowsOfOneTableThatReferenceEachOther([Values] bool asDataTongsWritesIt)
    {
        WritePackageWith("", """{ "FolderPath": "After Scripts", "QuenchSlot": "After" }""", "After Scripts");
        WriteReferencing("t", "n", true, "Insert/Update/Delete");
        WriteFile("", "t.tabledata", FileOf((1, null), (2, 1), (3, 2), (5, 1), (4, null)));
        Deploy(deliverData: true);
        LogWhatTriggersSee();
        WriteFile("", "t.tabledata", FileOf((4, null)));
        WriteReferencing("t", "n", true, "None");
        _asDataTongsWritesIt = asDataTongsWritesIt;

        Deliver(byScript: true, "Insert/Update/Delete", "id", FileOf((4, null)));

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.EqualTo(1));
        Assert.That(new[] { "D", "U" }.Select(w => Count($"SELECT COUNT(*) FROM {Table("log")} WHERE what = '{w}'")), Is.EqualTo(new long[] { 4, 0 }));
    }

    // Where the reference cannot be taken off, MySQL and MariaDB keep a row that references itself.
    [Test]
    public void ARowWithARequiredReferenceToItself_IsDeleted_WhereTheServerCan()
    {
        WritePackage("");
        WriteReferencing("t", "n", false, "Insert/Update/Delete");
        WriteFile("", "t.tabledata", FileOf((1, 1), (2, 1), (4, 4), (5, 4)));
        Deploy(deliverData: true);
        WriteFile("", "t.tabledata", FileOf((1, 1), (4, 4)));
        AssertThePreviewSaysWhatTheDeployDoes("the rows under it leave", stops: false);
        WriteFile("", "t.tabledata", FileOf((4, 4)));
        AssertThePreviewSaysWhatTheDeployDoes("it leaves", stops: Platform.GetBasePlatform() == Platform.MySQL);
    }

    // A key of a number and a text, delivered as Json and as Xml, among enough rows for a file to be read in parts.
    [TestCase("stays", "1", "b1", true)]
    [TestCase("the text changes", "1", "b2", false)]
    [TestCase("half of it is NULL", "1", null, false)]
    [TestCase("the row is new", "1", "b1", true, 7)]
    public void ThePreviewReadsAReferenceOfTwoColumns(string what, string number, string text, bool stops, int id = 1)
    {
        foreach (var encoding in new[] { "Json", "Xml" })
        {
            DropTables();
            var isXml = encoding == "Xml";
            var type = Platform.GetBasePlatform() == Platform.SqlServer ? "NVARCHAR(20)" : "VARCHAR(20)";
            WritePackage("");
            foreach (var (name, nullable, references) in new[] { ("t", "false", ""), ("kid", "true", $$"""{ "Name": "fk_nkd_two", "Columns": "a,b", {{Related}}, "RelatedColumns": "a,b" }""") })
                WriteFile("Tables", $"{name}.json", $$"""
                    { {{Identity(name)}}, "Columns": [ {{(name == "t" ? "" : """{ "Name": "id", "DataType": "INT", "Nullable": false }, """)}}{ "Name": "a", "DataType": "INT", "Nullable": {{nullable}} }, { "Name": "b", "DataType": "{{type}}", "Nullable": {{nullable}} } ],
                      "Indexes": [ { "Name": "{{PrimaryKey(name)}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "{{(name == "t" ? "a,b" : "id")}}" } ],
                      "ForeignKeys": [ {{references}} ],
                      "DataDelivery": { "ContentFile": "{{name}}.tabledata", "ContentEncoding": "{{encoding}}", "MergeType": "Insert/Update/Delete" } }
                    """);
            string Row(int? key, string a, string b)
            {
                var values = new[] { ("id", key?.ToString(CultureInfo.InvariantCulture)), ("a", a), ("b", b) }.Where(v => v.Item2 != null);
                return isXml ? $"<row>{string.Concat(values.Select(v => $"<c n=\"{v.Item1}\">{v.Item2}</c>"))}</row>" : $"{{{string.Join(",", values.Select(v => $"\"{v.Item1}\":{(v.Item1 == "b" ? $"\"{v.Item2}\"" : v.Item2)}"))}}}";
            }
            string Content(IEnumerable<string> rows) => isXml ? $"<rows>{string.Concat(rows)}</rows>" : $"[{string.Join(",", rows)}]";
            var others = Enumerable.Range(1000, 130).Select(n => n.ToString(CultureInfo.InvariantCulture)).ToList();
            string[] First(bool all) => all ? [Row(null, "1", "b1"), Row(null, "1", "b2")] : [Row(null, "1", "b2")];
            WriteFile("", "t.tabledata", Content(First(true).Concat(others.Select(n => Row(null, n, "b")))));
            WriteFile("", "kid.tabledata", Content(others.Select(n => Row(int.Parse(n, CultureInfo.InvariantCulture), n, "b")).Prepend(Row(1, "1", "b1"))));
            Deploy(deliverData: true);
            WriteFile("", "t.tabledata", Content(First(false).Concat(others.Select(n => Row(null, n, "b")))));
            WriteFile("", "kid.tabledata", Content(others.Select(n => Row(int.Parse(n, CultureInfo.InvariantCulture), n, "b")).Append(Row(id, number, text))));

            AssertThePreviewSaysWhatTheDeployDoes($"{what}, {encoding}", stops);
        }
    }

    private void LogWhatTriggersSee()
    {
        Exec($"CREATE TABLE {Table("log")} (what CHAR(1), id INT)");
        switch (Platform.GetBasePlatform())
        {
            case Platform.SqlServer:
                Exec($"EXEC('CREATE TRIGGER nkd_seen ON {Table("t")} AFTER UPDATE, DELETE AS INSERT INTO {Table("log")} SELECT CASE WHEN EXISTS (SELECT 1 FROM inserted) THEN ''U'' ELSE ''D'' END, id FROM deleted')");
                break;
            case Platform.PostgreSQL:
                Exec($"CREATE OR REPLACE FUNCTION nkd_seen() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN INSERT INTO {Table("log")} VALUES (LEFT(TG_OP, 1), OLD.id); RETURN NULL; END'");
                Exec($"CREATE TRIGGER nkd_seen AFTER UPDATE OR DELETE ON {Table("t")} FOR EACH ROW EXECUTE PROCEDURE nkd_seen()");
                break;
            default:
                foreach (var (name, what) in new[] { ("UPDATE", "U"), ("DELETE", "D") })
                    Exec($"CREATE TRIGGER nkd_seen_{what} AFTER {name} ON {Table("t")} FOR EACH ROW INSERT INTO {Table("log")} VALUES ('{what}', OLD.id)");
                break;
        }
    }

    // One child lets go of the row by a delete, the other by an update.
    [Test]
    public void ARowIsDeleted_WhereOneTableDeletesItsReferenceAndAnotherMovesIt([Values] bool bothLetGo)
    {
        WritePackage("");
        WriteReferencing("t", "n", true, "Insert/Update/Delete", references: null);
        WriteReferencing("kid", "n", true, "Insert/Update/Delete");
        WriteReferencing("leaf", "n", true, "Insert/Update");
        WriteFile("", "t.tabledata", FileOf((1, 1), (2, 2)));
        WriteFile("", "kid.tabledata", FileOf((1, 1), (2, 2)));
        WriteFile("", "leaf.tabledata", FileOf((1, 1), (2, 2)));
        Deploy(deliverData: true);
        WriteFile("", "t.tabledata", FileOf((2, 2)));
        WriteFile("", "kid.tabledata", FileOf((2, 2)));
        WriteFile("", "leaf.tabledata", FileOf((1, bothLetGo ? 2 : 1), (2, 2)));

        AssertThePreviewSaysWhatTheDeployDoes("both let go: " + bothLetGo, stops: !bothLetGo);

        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE id = 1"), Is.EqualTo(bothLetGo ? 0 : 1));
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("leaf")} WHERE id = 1 AND n = {(bothLetGo ? 2 : 1)}"), Is.EqualTo(1));
    }

    private void AssertThePreviewSaysWhatTheDeployDoes(string what, bool stops)
    {
        var rows = Count($"SELECT COUNT(*) FROM {Table("t")}");
        var preview = Deploy(whatIf: true, deliverData: true);
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.EqualTo(rows), "a preview changes nothing");

        Deploy(expectSuccess: !stops, deliverData: true);

        Assert.That(preview.Log.Where(l => l != null), Has.None.Contains("not checked whether"), what);
        if (stops)
        {
            Assert.That(preview.Log.Where(l => l != null), Has.Some.Match("^WARN .*nkd_t: The deploy would fail\\. .*still references"), what);
            Assert.That(preview.WouldFail(), Does.Match("dataDelivery .*nkd_t: .*still references"), what);
        }
        else Assert.That(preview.WouldFail(), Is.Empty, what);
    }

    private void AssertTheAlikeRows() =>
        Assert.That(new[] { "k = 5 AND v = 1 AND up = 1", "k = 5 AND v = 1 AND up = 2", "k = 5 AND v = 1 AND up IS NULL", "k = 5 AND v = 2 AND up = 3", "k = 6 AND up = 3", "1 = 1" }.Select(Kids),
            Is.EqualTo(new long[] { 1, 2, 1, 1, 1, 6 }));

    // Which of the two gets it makes no difference.
    [Test]
    public void NewRowsThatAreTheSame_AreDelivered_WithOrWithoutAPrimaryKey([Values("Insert", "Insert/Update", "Insert/Update/Delete")] string mergeType, [Values] bool numbered, [Values(0, 60)] int others)
    {
        WriteKidAndParent(mergeType, numbered, string.Join(",", Enumerable.Range(1000, others).Select(Kid).Prepend(Kid(5)).Append(Kid(5)).Append(Kid(5).Edited("\"v\":1,\"up\":1", "\"v\":null,\"up\":2"))));

        for (var deploy = 1; deploy <= 2; deploy++)
        {
            Deploy(deliverData: true);
            Assert.That(new[] { "v = 1 AND up = 1", "v IS NULL AND up = 2", "1 = 1" }.Select(w => Kids($"k = 5 AND {w}")), Is.EqualTo(new long[] { 2, 1, 3 }), $"deploy {deploy}");
            Assert.That(Kids("k >= 1000 AND up = 1"), Is.EqualTo(others), $"deploy {deploy}: the others");
        }
    }

    private void WriteTableOfAChain(string name, string columns, string foreignKey, string key, string mergeType, string rows)
    {
        WriteFile("Tables", $"{name}.json", $$"""
            { {{Identity(name)}}, "Columns": [ { "Name": "n", "DataType": "INT", "Nullable": false }, {{columns}} ],
              "Indexes": [ { "Name": "{{PrimaryKey(name)}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "n" } ],
              "ForeignKeys": [ { "Name": {{foreignKey}} } ],
              "DataDelivery": { "ContentFile": "{{name}}.tabledata", "MergeType": "{{mergeType}}", "MatchColumns": "{{key}}" } }
            """);
        WriteFile("", $"{name}.tabledata", rows);
    }

    private void WriteChain(string mergeType, bool required, string kids, string leaves)
    {
        WriteKidAndParent("Insert/Update", false, "");
        WriteTableOfAChain("kid", "{ \"Name\": \"k\", \"DataType\": \"INT\", \"Nullable\": false }, { \"Name\": \"up\", \"DataType\": \"INT\", \"Nullable\": true }",
            $"\"fk_nkd_up\", \"Columns\": \"up\", {Related}, \"RelatedColumns\": \"w\"", "k", mergeType, kids);
        WriteTableOfAChain("leaf", $"{{ \"Name\": \"kid\", \"DataType\": \"INT\", \"Nullable\": {(required ? "false" : "true")} }}",
            $"\"fk_nkd_kid\", \"Columns\": \"kid\", {Related.Replace("nkd_t", "nkd_kid")}, \"RelatedColumns\": \"n\"", "n", mergeType, leaves);
    }

    private const string ChainKids = "{\"n\":1,\"k\":5,\"up\":1},{\"n\":3,\"k\":6,\"up\":3},{\"n\":2,\"k\":5,\"up\":2}";

    [Test]
    public void AChainOfTables_WithRowsOfOneKeyInTheMiddle_IsDeliveredWithItsReferences([Values("Insert", "Insert/Update", "Insert/Update/Delete")] string mergeType, [Values] bool required)
    {
        WriteChain(mergeType, required, $"[{ChainKids}]", "[{\"n\":1,\"kid\":2},{\"n\":2,\"kid\":1},{\"n\":3,\"kid\":3}]");

        for (var deploy = 1; deploy <= 2; deploy++)
        {
            Deploy(deliverData: true);
            Assert.That(Kids("(n = 1 AND k = 5 AND up = 1) OR (n = 2 AND k = 5 AND up = 2) OR (n = 3 AND k = 6 AND up = 3)"), Is.EqualTo(3), $"deploy {deploy}: the middle");
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("leaf")} WHERE (n = 1 AND kid = 2) OR (n = 2 AND kid = 1) OR (n = 3 AND kid = 3)"), Is.EqualTo(3), $"deploy {deploy}: the end");
            Assert.That(Kids("1 = 1") + Count($"SELECT COUNT(*) FROM {Table("leaf")}"), Is.EqualTo(6), $"deploy {deploy}: rows in all");
        }
    }

    // A row leaves the middle of the chain together with the one that references it, or a deploy later.
    [Test]
    public void ADeletingChain_WithRowsOfOneKeyInTheMiddle_LosesTheRowsTheFilesNoLongerHave([Values] bool sharedKey, [Values] bool together)
    {
        var kids = sharedKey ? ChainKids : ChainKids.Edited("\"n\":2,\"k\":5", "\"n\":2,\"k\":7");
        WriteChain("Insert/Update/Delete", together, $"[{kids}]", "[{\"n\":1,\"kid\":2},{\"n\":2,\"kid\":1},{\"n\":3,\"kid\":3}]");
        Deploy(deliverData: true);

        WriteFile("", "leaf.tabledata", "[{\"n\":1,\"kid\":2},{\"n\":2,\"kid\":1}]");
        if (!together) Deploy(deliverData: true);
        WriteFile("", "kid.tabledata", $"[{kids.Edited("{\"n\":3,\"k\":6,\"up\":3},", "")}]");
        Deploy(deliverData: true);

        Assert.That(Kids("1 = 1"), Is.EqualTo(2));
        Assert.That(Kids("(n = 1 AND up = 1) OR (n = 2 AND up = 2)"), Is.EqualTo(2));
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("leaf")} WHERE (n = 1 AND kid = 2) OR (n = 2 AND kid = 1)"), Is.EqualTo(2));
        Assert.That(Count($"SELECT COUNT(*) FROM {Table("leaf")}"), Is.EqualTo(2));
    }

    // The rows of the file for one of two tables that reference each other: c is unique, and with two rows alike in all but the reference it is NULL in both.
    private static string Mutual(bool alike) =>
        $"[{{\"c\":1,\"k\":6,\"up\":2}},{{\"c\":2,\"k\":7,\"up\":null}},{{\"c\":{(alike ? "null" : "3")},\"k\":5,\"up\":1}},{{\"c\":{(alike ? "null" : "4")},\"k\":5,\"up\":2}}]";

    [Test]
    public void TwoTablesThatReferenceEachOther_AndRepeatTheirKeys_KeepTheirReferences([Values("Insert", "Insert/Update")] string mergeType, [Values] bool alike, [Values] bool numbered)
    {
        if (alike && Platform.GetBasePlatform() == Platform.SqlServer) Assert.Ignore("A unique index of SQL Server takes one NULL, so two rows alike in all but the reference cannot be stored.");
        WritePackage("");
        foreach (var (name, other) in new[] { ("t", "kid"), ("kid", "t") })
        {
            WriteFile("Tables", $"{name}.json", $$"""
                { {{Identity(name)}}, "Columns": [ {{(numbered ? NumberedColumn + ", " : "")}}{ "Name": "c", "DataType": "INT", "Nullable": true }, { "Name": "k", "DataType": "INT", "Nullable": false }, { "Name": "up", "DataType": "INT", "Nullable": true } ],
                  "Indexes": [ { "Name": "ux_nkd_{{name}}", "Unique": true, "IndexColumns": "c" }{{(numbered ? $$""", { "Name": "{{PrimaryKey(name)}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "n" }""" : "")}} ],
                  "ForeignKeys": [ { "Name": "fk_nkd_{{(name == "t" ? "x" : "up")}}", "Columns": "up", {{Related.Replace("nkd_t", $"nkd_{other}")}}, "RelatedColumns": "c" } ],
                  "DataDelivery": { "ContentFile": "{{name}}.tabledata", "MergeType": "{{mergeType}}", "MatchColumns": "k" } }
                """);
            WriteFile("", $"{name}.tabledata", Mutual(alike));
        }

        for (var deploy = 1; deploy <= 2; deploy++)
        {
            Deploy(whatIf: true, deliverData: true);
            Deploy(deliverData: true);
            foreach (var name in new[] { "t", "kid" })
            {
                Assert.That(new[] { "c = 1 AND k = 6 AND up = 2", "c = 2 AND k = 7 AND up IS NULL", $"c {(alike ? "IS NULL" : "= 3")} AND k = 5 AND up = 1", $"c {(alike ? "IS NULL" : "= 4")} AND k = 5 AND up = 2", "1 = 1" }
                    .Select(w => Count($"SELECT COUNT(*) FROM {Table(name)} WHERE {w}")), Is.EqualTo(new long[] { 1, 1, 1, 1, 4 }), $"deploy {deploy}, {name}");
            }
        }

        // The first deploy adds the foreign keys after the data; rows that come later meet them.
        var c = alike ? "null" : "5";
        foreach (var name in new[] { "t", "kid" })
            WriteFile("", $"{name}.tabledata", Mutual(alike).Edited("}]", $"}},{{\"c\":{c},\"k\":8,\"up\":1}},{{\"c\":{(alike ? "null" : "6")},\"k\":8,\"up\":2}}]"));
        Deploy(deliverData: true);
        foreach (var name in new[] { "t", "kid" })
            Assert.That(new[] { "k = 8 AND up = 1", "k = 8 AND up = 2", "k = 5 AND up = 1", "k = 5 AND up = 2", "1 = 1" }.Select(w => Count($"SELECT COUNT(*) FROM {Table(name)} WHERE {w}")), Is.EqualTo(new long[] { 1, 1, 1, 1, 6 }), $"rows added later, {name}");
    }

    /// <summary>Rows that reference their own table and differ in nothing else: MySQL and MariaDB check each reference as the row goes in, so it is filled after.</summary>
    protected void RowsThatReferenceTheirOwnTable_AndDifferInNothingElse(string mergeType, bool ownPrimaryKey, bool unique)
    {
        if (!unique && Platform == Platform.MySQL && Count("SELECT SUBSTRING_INDEX(VERSION(), '.', 1) * 100 + SUBSTRING_INDEX(SUBSTRING_INDEX(VERSION(), '.', 2), '.', -1)") >= 804)
            Assert.Ignore("MySQL 8.4 takes no foreign key to a column that is not unique.");
        var r = unique ? "null" : "9";
        WritePackage("");
        WriteFile("Tables", "kid.json", $$"""
            { {{Identity("kid")}}, "Columns": [ {{(ownPrimaryKey ? NumberedColumn + ", " : "")}}{ "Name": "r", "DataType": "INT", "Nullable": true }, { "Name": "k", "DataType": "INT", "Nullable": false }, { "Name": "up", "DataType": "INT", "Nullable": true } ],
              "Indexes": [ { "Name": "ux_nkd_r", "Unique": {{(unique ? "true" : "false")}}, "IndexColumns": "r" }{{(ownPrimaryKey ? ", { \"Name\": \"PRIMARY\", \"PrimaryKey\": true, \"Unique\": true, \"IndexColumns\": \"n\" }" : "")}} ],
              "ForeignKeys": [ { "Name": "fk_nkd_up", "Columns": "up", {{Related.Replace("nkd_t", "nkd_kid")}}, "RelatedColumns": "r" } ],
              "DataDelivery": { "ContentFile": "kid.tabledata", "MergeType": "{{mergeType}}", "MatchColumns": "k" } }
            """);
        WriteFile("", "kid.tabledata", $"[{{\"r\":{r},\"k\":5,\"up\":1}},{{\"r\":{r},\"k\":5,\"up\":2}},{{\"r\":1,\"k\":6,\"up\":null}},{{\"r\":2,\"k\":7,\"up\":{(unique ? 1 : 9)}}}]");

        for (var deploy = 1; deploy <= 2; deploy++)
        {
            Deploy(deliverData: true);
            Assert.That(new[] { "k = 5 AND up = 1", "k = 5 AND up = 2", "r = 1 AND up IS NULL", $"r = 2 AND up = {(unique ? 1 : 9)}", "1 = 1" }.Select(Kids), Is.EqualTo(new long[] { 1, 1, 1, 1, 4 }), $"deploy {deploy}");
        }
    }

    // What a trigger changes in the row, the file no longer finds. So the reference cannot be filled, and the rows are taken out again.
    [Test]
    public void ARowOfASharedKey_ThatIsStoredWithAnotherValue_IsRefused_AndTakenBack([Values("Insert", "Insert/Update")] string mergeType)
    {
        WriteKidAndParent(mergeType, numbered: false, AlikeRows.Edited("\"k\":5,\"v\":2", "\"k\":5,\"v\":20"));
        Deploy();
        ChangeTheValueOfANewKid();

        for (var deploy = 1; deploy <= 2; deploy++)
        {
            var log = Deploy(expectSuccess: false, deliverData: true).Log.Where(l => l != null && (l.Contains("rror", StringComparison.Ordinal) || l.Contains("kid", StringComparison.Ordinal))).ToList();
            Assert.That(log, Has.Some.Match("[Tt]wo rows of the data would change the same row of .*nkd_kid"), $"deploy {deploy}");
            Assert.That(Kids("1 = 1"), Is.Zero, $"deploy {deploy}: rows stored");
        }
    }

    /// <summary>Has the server store 21 where a new row of the table has v = 20.</summary>
    protected abstract void ChangeTheValueOfANewKid();

    // As after an extraction from the same table: there is nothing to do, so nothing to refuse.
    [Test]
    public void RowsAlikeInAllButTheReference_ThatTheTableHolds_AreLeftAlone([Values("Insert", "Insert/Update")] string mergeType)
    {
        WriteKidAndParent(mergeType, numbered: false, AlikeRows);
        Deploy();
        Exec($"INSERT INTO {Table("t")} (id, w, x) VALUES (1, 1, 1), (2, 2, 2), (3, 3, 3)");
        Exec($"INSERT INTO {Table("kid")} (k, v, up) VALUES (5, 1, 1), (5, 1, 2), (6, 1, 3), (5, 1, 2), (5, 1, NULL), (5, 2, 3)");

        Deploy(whatIf: true, deliverData: true);
        Deploy(deliverData: true);

        Assert.That(new[] { "v = 1 AND up = 1", "v = 1 AND up = 2", "v = 1 AND up IS NULL", "v = 2 AND up = 3", "1 = 1" }.Select(w => Kids($"k = 5 AND {w}")), Is.EqualTo(new long[] { 1, 2, 1, 1, 5 }));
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
        var preview = Deliver(byScript, "Insert/Update", "id", rows, whatIf: true);
        var run = Deliver(byScript, "Insert/Update", "id", rows, expectSuccess: false);

        Assert.That(Said(run), Does.Match(TwoRows.ToString()), "the deploy");
        Assert.That(WouldFail(preview), Has.Length.EqualTo(1), "the preview warns: the stored rows decide it, and a script may change them first\n" + string.Join("\n", preview.Log));
        Assert.That(Said(preview), Is.EqualTo(Said(run)).IgnoreCase, "the preview says the same, before it says what it compared with");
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
        // A server without a JSON_TABLE it can use reads the file value by value, which took 2026.12.0 as long.
        // Twice the worst of 36 deploys on an idle machine.
        var (others, seconds) = Platform.GetBasePlatform() == Platform.MySQL && TheServersLine().InParts ? (2000, 20) : (20000, 10);

        TimeBound.AssertUnder(seconds, () => SecondsOfThreeDeploys(byScript, indexOnTheKey ? IndexOnTheKey : "", others));
    }

    private double[] SecondsOfThreeDeploys(bool byScript, string index, int others)
    {
        DropTables();
        _uniqueW = false;
        _asDataTongsWritesIt = true;
        DeployTheTable(index);
        // Statistics from before the first deploy make MySQL and MariaDB pass over an index, which they otherwise do only now and then.
        if (Platform.GetBasePlatform() == Platform.MySQL) Exec($"ALTER TABLE {Table("t")} STATS_PERSISTENT = 1, STATS_AUTO_RECALC = 0");

        var seconds = new List<double>();
        foreach (var (deploy, x) in new[] { (1, 1), (2, 1), (3, 3) })
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Deliver(byScript, "Insert/Update/Delete", "id", Among(others, $"{{\"id\":1,\"w\":1,\"x\":{x}}}", "{\"id\":null,\"w\":7,\"x\":7}"), index: index);

            seconds.Add(watch.Elapsed.TotalSeconds);
            TestContext.Out.WriteLine($"deploy {deploy}: {watch.Elapsed.TotalSeconds:F1} s");
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")}"), Is.EqualTo(others + 2), $"deploy {deploy}: rows in all");
            Assert.That(Count($"SELECT COUNT(*) FROM {Table("t")} WHERE (id = 1 AND x = {x}) OR (id IS NULL AND w = 7)"), Is.EqualTo(2), $"deploy {deploy}: the changed row and the one whose key is NULL");
        }
        return seconds.ToArray();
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
        TimeBound.AssertUnder(30, SecondsOfTwoDeploysOfOneKey);
    }

    private double[] SecondsOfTwoDeploysOfOneKey()
    {
        const int number = 2000;
        DropTables();
        _uniqueW = false;
        DeployTheTable();
        var rows = "[" + string.Join(",", Enumerable.Range(1, number).Select(n => $"{{\"id\":null,\"w\":{n},\"x\":{n}}}")) + "]";
        Exec($"DELETE FROM {Table("t")}");

        var seconds = new List<double>();
        foreach (var deploy in new[] { 1, 2 })
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Deliver(false, "Insert/Update/Delete", "id", rows);

            seconds.Add(watch.Elapsed.TotalSeconds);
            TestContext.Out.WriteLine($"{number} rows of one key, deploy {deploy}: {watch.Elapsed.TotalSeconds:0.0} s with the tool's whole run");
            Assert.That(RowsWithoutAKey(), Is.EqualTo(number), $"deploy {deploy}");
        }
        return seconds.ToArray();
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
    protected void ASmallFile_IntoALargeTable(bool indexOnTheKey, double seconds, bool statisticsOfAnEmptyTable = false) =>
        TimeBound.AssertUnder(seconds, () => [SecondsOfASmallFile(indexOnTheKey, statisticsOfAnEmptyTable)]);

    private double SecondsOfASmallFile(bool indexOnTheKey, bool statisticsOfAnEmptyTable)
    {
        DropTables();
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
        return watch.Elapsed.TotalSeconds;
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

    // The preview runs no script, so it cannot know what one would change. It says so where it warns.
    [Test]
    public void AScriptThatPutsTheRowsRightFirst_IsNotCountedByThePreview_WhichSaysSo()
    {
        DeployTheTable();
        Exec($"INSERT INTO {Table("t")} (id, w, x) VALUES (NULL, 8, 8)");
        WritePackageWith("", """{ "FolderPath": "Before Scripts", "QuenchSlot": "Before" }""", "Before Scripts");
        WriteFile("Before Scripts", "repair.sql", $"UPDATE {Table("t")} SET x = 9 WHERE w = 8");
        const string rows = "[{\"id\":null,\"w\":7,\"x\":7},{\"id\":null,\"w\":8,\"x\":9}]";

        var preview = Deliver(false, "Insert/Update", "id", rows, whatIf: true);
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
