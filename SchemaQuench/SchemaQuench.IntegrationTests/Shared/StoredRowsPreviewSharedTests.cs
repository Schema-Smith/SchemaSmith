// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A preview of a change that rows in the table now would stop. The preview listed the change and ended with exit code 0,
/// and the deploy of the same package then failed on the rows.
/// </summary>
[NonParallelizable]
public abstract class StoredRowsPreviewSharedTests : ObjectScriptDeployFixture
{
    private bool IsSqlServer => Platform.GetBasePlatform() == Platform.SqlServer;
    private bool IsPostgreSql => Platform.GetBasePlatform() == Platform.PostgreSQL;

    private string Qualified(string table) => IsSqlServer ? $"dbo.{table}" : IsPostgreSql ? $"public.{table}" : $"`{MainDb}`.{table}";
    private string FileName(string table) => IsSqlServer ? $"dbo.{table}.json" : IsPostgreSql ? $"public.{table}.json" : $"{table}.json";
    private string N(string name) => IsSqlServer ? $"[{name}]" : name;
    private static string Bare(string name) => (name ?? "").Replace("[", "").Replace("]", "").Replace("\"", "").Replace("`", "");

    private JObject Table(string table)
    {
        var json = new JObject { ["Name"] = N(table) };
        if (IsSqlServer) json["Schema"] = "[dbo]";
        if (IsPostgreSql) json["Schema"] = "public";
        json["Columns"] = new JArray(Column("id", nullable: false));
        json["Indexes"] = new JArray(new JObject
        {
            ["Name"] = IsSqlServer ? $"[PK_{table}]" : IsPostgreSql ? $"pk_{table}" : "PRIMARY", ["PrimaryKey"] = true, ["Unique"] = true, ["IndexColumns"] = N("id"),
        });
        return json;
    }

    private JObject Column(string name, bool nullable = true, string type = null, string defaultValue = null, string old = null)
    {
        var column = new JObject { ["Name"] = N(name), ["DataType"] = type ?? (IsPostgreSql ? "integer" : "INT"), ["Nullable"] = nullable };
        if (defaultValue != null) column["Default"] = defaultValue;
        if (old != null) column["OldName"] = N(old);
        return column;
    }

    private static JObject With(JObject table, string list, JObject item)
    {
        var copy = (JObject)table.DeepClone();
        if (copy[list] is not JArray items) copy[list] = items = [];
        items.Add(item);
        return copy;
    }

    private JObject Unique(string columns) => new() { ["Name"] = N("ux_sr"), ["Unique"] = true, ["IndexColumns"] = columns };
    private JObject Check(string expression) => new() { ["Name"] = N("ck_sr"), ["Expression"] = expression };

    private JObject ForeignKey()
    {
        var key = new JObject { ["Name"] = N("fk_sr"), ["Columns"] = N("a"), ["RelatedTable"] = N("sr_parent"), ["RelatedColumns"] = N("id") };
        if (IsSqlServer) key["RelatedTableSchema"] = "[dbo]";
        if (IsPostgreSql) key["RelatedTableSchema"] = "public";
        return key;
    }

    private void Package(params JObject[] tables)
    {
        foreach (var table in tables) WriteFile("Tables", FileName(Bare((string)table["Name"])), table.ToString());
    }

    private static string[] WouldFail(DeployResult result) => result.Audit.Where(r => r.Action == "wouldFail")
        .Select(r => $"{r.ObjectType} {Bare(r.ObjectName)}: {r.Detail}").ToArray();

    [SetUp]
    [TearDown]
    public void DropTheTables()
    {
        foreach (var table in new[] { "sr_t", "sr_parent", "sr_new" })
        {
            for (var i = 0; i < _cells; i++) Exec($"DROP TABLE IF EXISTS {Qualified($"{table}{i:00}")}");
            Exec($"DROP TABLE IF EXISTS {Qualified(table)}");
        }
    }

    private bool IsVersion(string pattern) => Count($"SELECT VERSION() REGEXP '{pattern}'") == 1;
    private bool Checks => Platform.GetBasePlatform() != Platform.MySQL || Count("SELECT SchemaSmith_SupportsCheckConstraints()") == 1;

    // MySQL and MariaDB refuse a value that does not fit only under a strict sql_mode.
    private bool RefusesMisfits => Platform.GetBasePlatform() != Platform.MySQL || Count("SELECT @@GLOBAL.sql_mode LIKE '%STRICT%'") == 1;

    private void StartWith(string rows)
    {
        WritePackage("");
        Package(Table("sr_parent"), With(Table("sr_t"), "Columns", Column("a")));
        Deploy();
        Exec($"INSERT INTO {Qualified("sr_parent")} (id) VALUES (5)");
        Exec($"INSERT INTO {Qualified("sr_t")} (id, a) VALUES {rows}");
    }

    [TestCase("unique index")]
    [TestCase("foreign key")]
    [TestCase("not null")]
    [TestCase("check")]
    public void AChangeThatStoredRowsWouldStop_IsNamedByThePreview(string change)
    {
        if (change == "check" && !Checks) Assert.Ignore("SchemaSmith deploys no CHECK constraints to this version");
        if (change == "not null" && !RefusesMisfits) Assert.Ignore("without a strict sql_mode the server stores a NULL as 0");
        StartWith(change == "not null" ? "(1, 5), (2, NULL), (3, NULL)" : "(1, 7), (2, 7), (3, 5)");
        var table = With(Table("sr_t"), "Columns", Column("a", nullable: change != "not null"));
        Package(change switch
        {
            "unique index" => With(table, "Indexes", Unique(N("a"))),
            "foreign key" => With(table, "ForeignKeys", ForeignKey()),
            "check" => With(table, "CheckConstraints", Check($"{N("a")} < 6")),
            _ => table,
        });

        var preview = Deploy(whatIf: true);
        var deploy = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(deploy.Failure, Is.Not.Null, "setup: the rows stop the deploy");
            Assert.That(WouldFail(preview), Has.Length.EqualTo(1).And.All.Contains("sr_t.").And.All.Contains("2 row(s)"), string.Join(" | ", preview.Log));
            Assert.That(preview.Log, Has.Some.Contains("Would refuse").And.Contains("2 row(s)"));
        });

        Exec($"UPDATE {Qualified("sr_t")} SET a = NULL WHERE id = 1");
        Exec($"UPDATE {Qualified("sr_t")} SET a = {(change == "not null" ? "1" : "5")} WHERE id = 2");
        Exec($"UPDATE {Qualified("sr_t")} SET a = {(change == "foreign key" ? "5" : "4")} WHERE id {(change == "not null" ? "<>" : "=")} {(change == "not null" ? "0" : "3")}");
        Assert.That(WouldFail(Deploy(whatIf: true)), Is.Empty, "the rows fit now");
        Deploy();
    }

    // The value every stored row gets is the same one.
    [Test]
    public void AUniqueIndexOnANewColumnWithADefault_IsNamed()
    {
        StartWith("(1, 1), (2, 2)");
        Package(With(With(With(Table("sr_t"), "Columns", Column("a")), "Columns", Column("b", nullable: false, defaultValue: "3")), "Indexes", Unique(N("b"))));

        var preview = Deploy(whatIf: true);
        Deploy(expectSuccess: false);

        Assert.That(WouldFail(preview), Has.Length.EqualTo(1).And.All.Contains("sr_t.ux_sr: 2 row(s)"));
    }

    // Lists hold the column's name as the server has it now; a check is written with the new one.
    [Test]
    public void ACheckAndAnIndexOverARenamedColumn_AreRead()
    {
        StartWith("(1, 7), (2, 7)");
        var table = With(Table("sr_t"), "Columns", Column("b", old: "a"));
        Package(With(With(table, "CheckConstraints", Check($"{N("b")} < 6")), "Indexes", Unique(N("b"))));

        Assert.That(WouldFail(Deploy(whatIf: true)), Has.Length.EqualTo(Checks ? 2 : 1));
    }

    [Test]
    public void AUniqueIndexOfAnIndexOnlyTemplate_IsNamed()
    {
        StartWith("(1, 7), (2, 7), (3, 5)");
        WritePackageWith(", \"IndexOnlyTableQuenches\": true", "");
        Package(With(With(Table("sr_t"), "Columns", Column("a")), "Indexes", Unique(N("a"))));

        var preview = Deploy(whatIf: true);
        var deploy = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(deploy.Failure, Is.Not.Null, "setup: the rows stop the deploy");
            Assert.That(WouldFail(preview), Has.Length.EqualTo(1).And.All.Contains("sr_t.ux_sr: 2 row(s)"), string.Join(" | ", preview.Log));
        });
    }

    // It asks what differs, and its account need not be one that can read the tables.
    [Test]
    public void ADriftCheck_SaysNothingOfTheStoredRows()
    {
        StartWith("(1, 7), (2, 7)");
        Package(With(With(Table("sr_t"), "Columns", Column("a")), "Indexes", Unique(N("a"))));

        var run = RunDrift("--Drift", new Dictionary<string, string> { ["KindleTheForge"] = "false" });

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(5), run.Describe());
            Assert.That(run.Log, Has.Some.Contains("ux_sr"), run.Describe());
            Assert.That(run.Log, Has.None.Contains("Would refuse").And.None.Contains("was not checked"), run.Describe());
        });
    }

    // Foreign keys come after the data in a deploy, so rows the package delivers can be the ones the key needs.
    [Test]
    public void AForeignKeyToATableThePackageDelivers_IsNotForeseen()
    {
        if (Platform == Platform.MySQL && IsVersion("^5[.]")) Assert.Ignore("MySQL 5.7 has no JSON_TABLE, which the data delivery needs");
        StartWith("(1, 7), (2, 7)");
        WriteFile("", "sr_parent.tabledata", "[ { \"id\": 7 } ]");
        var parent = Table("sr_parent");
        parent["DataDelivery"] = new JObject { ["MergeType"] = "Insert/Update", ["ContentFile"] = "sr_parent.tabledata", ["MatchColumns"] = N("id") };
        Package(parent, With(With(Table("sr_t"), "Columns", Column("a")), "ForeignKeys", ForeignKey()));

        var preview = Deploy(whatIf: true, deliverData: true);
        Deploy(deliverData: true);

        Assert.That(WouldFail(preview), Is.Empty);
        Assert.That(preview.Log, Has.Some.Contains("fk_sr was not checked").Or.Some.Contains("fk_sr] was not checked"));
    }

    private bool WhateverTheRows(Cell cell) => Platform.GetBasePlatform() == Platform.MySQL ? cell.Name.StartsWith("AUTO_INCREMENT")
        : cell.Name.Contains("a number to a date") || (IsPostgreSql && cell.Name.StartsWith("text to a date"));

    private sealed record Cell(string Name, JObject Before, string Rows, JObject After, bool Stops, Platform? Only = null, Platform? Not = null, JObject ParentBefore = null, JObject ParentAfter = null);

    private JObject Of(params JObject[] columns) => columns.Aggregate(Table("sr_t"), (table, column) => With(table, "Columns", column));

    private IEnumerable<Cell> Cells()
    {
        var text = IsPostgreSql ? "text" : "VARCHAR(20)";
        var a = Column("a");
        var plain = Of(a);
        var two = Of(a, Column("b"));
        var words = Of(Column("a", type: text));
        var computed = Column("g", type: IsSqlServer ? "INT" : null);
        if (IsSqlServer) computed.Remove("DataType");
        computed[IsSqlServer ? "ComputedExpression" : "GenerationExpression"] = IsSqlServer ? "[a] * 0" : "a * 0";
        if (!IsSqlServer) computed["Generated"] = IsPostgreSql ? "ALWAYS" : "STORED";
        if (IsSqlServer) computed["Persisted"] = true;
        var checkedColumn = Column("a");
        checkedColumn["CheckExpression"] = $"{N("a")} < 6";

        var refuses = RefusesMisfits;
        var dated = Table("sr_parent");
        dated["Columns"]![0]!["DataType"] = "DATE";
        var onNew = ForeignKey();
        onNew["Columns"] = N("b");
        yield return new("unique over two columns, one pair repeated", two, "(1, 1, 1), (2, 1, 2), (3, 1, 1)", With(two, "Indexes", Unique($"{N("a")},{N("b")}")), true);
        yield return new("unique over two columns, no pair repeated", two, "(1, 1, 1), (2, 1, 2), (3, 2, 1)", With(two, "Indexes", Unique($"{N("a")},{N("b")}")), false);
        yield return new("unique, NULL repeated", plain, "(1, NULL), (2, NULL)", With(plain, "Indexes", Unique(N("a"))), IsSqlServer);
        yield return new("unique descending, repeated", plain, "(1, 7), (2, 7)", With(plain, "Indexes", Unique($"{N("a")} DESC")), true, Not: Platform.MySQL);
        yield return new("unique with a filter, repeat outside it", plain, "(1, 7), (2, 7)", Filtered("> 10"), false, Not: Platform.MySQL);
        yield return new("unique with a filter, repeat inside it", plain, "(1, 7), (2, 7)", Filtered("< 10"), true, Not: Platform.MySQL);
        yield return new("unique over a prefix, repeated", words, "(1, 'abcd'), (2, 'abce')", With(words, "Indexes", Unique("a(3)")), true, Only: Platform.MySQL);
        yield return new("unique over a prefix, not repeated", words, "(1, 'abcd'), (2, 'abde')", With(words, "Indexes", Unique("a(3)")), false, Only: Platform.MySQL);
        yield return new("unique over an expression, repeated", words, "(1, 'A'), (2, 'a')", With(words, "Indexes", Unique("lower(a)")), true, Only: Platform.PostgreSQL);
        yield return new("unique over an expression, not repeated", words, "(1, 'A'), (2, 'b')", With(words, "Indexes", Unique("lower(a)")), false, Only: Platform.PostgreSQL);
        yield return new("unique over a new generated column", plain, "(1, 7), (2, 8)", With(Of(a, computed), "Indexes", Unique(N("g"))), true);
        yield return new("unique over a new column without a default", plain, "(1, 7), (2, 8)", With(two, "Indexes", Unique(N("b"))), IsSqlServer);
        yield return new("unique over a new NOT NULL column without a default", plain, "(1, 7), (2, 8)", With(Of(a, Column("b", nullable: false)), "Indexes", Unique(N("b"))), true);
        yield return new("new NOT NULL column without a default", plain, "(1, 7), (2, 8)", Of(a, Column("b", nullable: false)), Platform.GetBasePlatform() != Platform.MySQL);
        if (Checks) yield return new("check a NULL row passes", plain, "(1, NULL)", With(plain, "CheckConstraints", Check($"{N("a")} < 6")), false);
        if (Checks) yield return new("check on a new column with a default that breaks it", plain, "(1, 7)", With(Of(a, Column("b", nullable: false, defaultValue: "9")), "CheckConstraints", Check($"{N("b")} < 6")), true);
        yield return new("a check that fails on a row", plain, "(1, 7)", With(plain, "CheckConstraints", Check($"1 / ({N("a")} - 7) < 6")), true, Not: Platform.MySQL);
        yield return new("a column's own check", plain, "(1, 7)", Of(checkedColumn), true, Not: Platform.MySQL);
        yield return new("a column's own check, rows fit", plain, "(1, 3)", Of(checkedColumn), false, Not: Platform.MySQL);
        yield return new("foreign key, NULL row", plain, "(1, NULL), (2, 5)", With(plain, "ForeignKeys", ForeignKey()), false);
        yield return new("NOT NULL with a default, NULL row", plain, "(1, NULL)", Of(Column("a", nullable: false, defaultValue: "3")), refuses);
        yield return new("text to a number, rows that are numbers", words, "(1, '12')", plain, false);
        yield return new("text to a number, a row that is not", words, "(1, 'x')", plain, refuses);
        yield return new("a shorter column, a row that is too long", words, "(1, 'abcdef')", Of(Column("a", type: "VARCHAR(5)")), refuses);
        yield return new("a shorter column, rows that fit", words, "(1, 'abcde')", Of(Column("a", type: "VARCHAR(5)")), false);
        yield return new("a smaller number, a row that is too large", plain, "(1, 70000)", Of(Column("a", type: "SMALLINT")), refuses);
        yield return new("a smaller number, rows that fit", plain, "(1, 7)", Of(Column("a", type: "SMALLINT")), false);
        yield return new("text to a number, NULL and a value too large", words, "(1, NULL), (2, '3000000000')", plain, refuses);
        yield return new("fewer digits, a row that is too large", Of(Column("a", type: "DECIMAL(10,2)")), "(1, 12345.67)", Of(Column("a", type: "DECIMAL(5,2)")), refuses);
        yield return new("fewer digits, rows that fit", Of(Column("a", type: "DECIMAL(10,2)")), "(1, 123.45)", Of(Column("a", type: "DECIMAL(5,2)")), false);
        yield return new("text to a date, a row that is not", words, "(1, 'x')", Of(Column("a", type: "DATE")), refuses);
        yield return new("text to a date, rows that are dates", words, "(1, '2026-01-02')", Of(Column("a", type: "DATE")), IsPostgreSql);
        yield return new("a number to a date", plain, "(1, 7)", Of(Column("a", type: "DATE")), refuses);
        yield return new("a shorter column under a unique index, a row that is too long", With(words, "Indexes", Unique(N("a"))), "(1, 'abcdef')", With(Of(Column("a", type: "VARCHAR(5)")), "Indexes", Unique(N("a"))), refuses);
        yield return new("text to a number under a unique index, a row that is not", With(words, "Indexes", Unique(N("a"))), "(1, 'x')", With(plain, "Indexes", Unique(N("a"))), refuses);
        // Without a strict sql_mode MySQL 8 and MariaDB differ here; what the keys need is counted before the change.
        if (refuses) yield return new("a key and its foreign key, a number to a date", With(plain, "ForeignKeys", ForeignKey()), "(1, 5)", With(Of(Column("a", type: "DATE")), "ForeignKeys", ForeignKey()), true, ParentAfter: dated);
        yield return new("foreign key on a new column with a default, no such row", plain, "(1, 7)", With(Of(a, Column("b", nullable: false, defaultValue: "9")), "ForeignKeys", onNew), true);
        yield return new("foreign key on a new column with a default, a row with it", plain, "(1, 7)", With(Of(a, Column("b", nullable: false, defaultValue: "5")), "ForeignKeys", onNew), false);
        var toNew = ForeignKey();
        toNew["RelatedTable"] = N("sr_new");
        yield return new("foreign key to a table the deploy creates, a row with a value", plain, "(1, 7)", With(plain, "ForeignKeys", toNew), true);
        yield return new("foreign key to a table the deploy creates, NULL row", plain, "(1, NULL)", With(plain, "ForeignKeys", toNew), false);
        if (Platform.GetBasePlatform() != Platform.MySQL) yield break;
        var numbered = Column("a", nullable: false);
        numbered["AutoIncrement"] = true;
        yield return new("a nullable unique column declared AUTO_INCREMENT, rows without a value", With(plain, "Indexes", Unique("a")), "(1, 0), (2, NULL), (3, NULL), (4, 7)", With(Of(numbered), "Indexes", Unique("a")), Platform == Platform.MariaDb);
        yield return new("a nullable unique column declared AUTO_INCREMENT, NULL rows only", With(plain, "Indexes", Unique("a")), "(1, NULL), (2, NULL), (4, 7)", With(Of(numbered), "Indexes", Unique("a")), false);
        var keyed = With(plain, "ForeignKeys", ForeignKey());
        var counting = Table("sr_parent");
        counting["Columns"]![0]!["AutoIncrement"] = true;
        yield return new("AUTO_INCREMENT put on a key a foreign key points at", keyed, "(1, 5)", keyed, KeyedColumnKeepsItsNumbering, ParentAfter: counting);
        yield return new("AUTO_INCREMENT taken off a key a foreign key points at", keyed, "(1, 5)", keyed, KeyedColumnKeepsItsNumbering, ParentBefore: counting, ParentAfter: Table("sr_parent"));
        var own = ForeignKey();
        own["Columns"] = "id";
        var shared = With(plain, "ForeignKeys", own);
        var sharedCounting = (JObject)shared.DeepClone();
        sharedCounting["Columns"]![0]!["AutoIncrement"] = true;
        yield return new("AUTO_INCREMENT put on a column with a foreign key", shared, "(5, 1)", sharedCounting, KeyedColumnKeepsItsNumbering);
    }

    // MariaDB up to 10.3, and 10.6 up to 10.6.8 at least, refuse it as MySQL does.
    private bool KeyedColumnKeepsItsNumbering => Platform != Platform.MariaDb || IsVersion("^10[.]([23][.]|6[.][0-8]([^0-9]|$))");

    private JObject Filtered(string condition)
    {
        var index = Unique(N("a"));
        index["FilterExpression"] = $"{N("a")} {condition}";
        return With(Of(Column("a")), "Indexes", index);
    }

    private int _cells;

    // A cell that changes nothing in the referenced table shares one.
    private static bool OwnParent(Cell cell) => cell.ParentAfter != null;

    private static string Numbered(JObject table, int cell, bool ownParent) =>
        System.Text.RegularExpressions.Regex.Replace(table.ToString(), @"\b(PK_|pk_)?(sr_t|" + (ownParent ? "sr_parent|" : "") + @"sr_new|ux_sr|fk_sr|ck_sr)\b", $"${{1}}${{2}}{cell:00}");

    private static JObject Of(JObject table, int cell, bool ownParent = false) => JObject.Parse(Numbered(table, cell, ownParent));

    // Each cell has tables of its own, so one preview answers for all of them. That a deploy stops at each cell marked so was
    // measured one by one; those that are not marked are deployed here.
    [Test]
    public void ThePreviewNamesAStop_ExactlyWhereTheDeployStops()
    {
        var cells = Cells().Where(c => (c.Only == null || c.Only == Platform.GetBasePlatform()) && (c.Not == null || c.Not != Platform.GetBasePlatform())).ToList();
        WritePackage("");
        _cells = cells.Count;
        Package(Table("sr_parent"));
        void Before(int i)
        {
            if (OwnParent(cells[i])) Package(Of(cells[i].ParentBefore ?? Table("sr_parent"), i, true));
            Package(Of(cells[i].Before, i, OwnParent(cells[i])));
        }
        for (var i = 0; i < cells.Count; i++) Before(i);
        Deploy();
        Exec($"INSERT INTO {Qualified("sr_parent")} (id) VALUES (5)");
        for (var i = 0; i < cells.Count; i++)
        {
            if (OwnParent(cells[i])) Exec($"INSERT INTO {Qualified($"sr_parent{i:00}")} (id) VALUES (5)");
            Exec($"INSERT INTO {Qualified($"sr_t{i:00}")} VALUES {cells[i].Rows}");
        }

        void Change(Func<Cell, bool> which)
        {
            for (var i = 0; i < cells.Count; i++)
            {
                if (!which(cells[i])) continue;
                if (OwnParent(cells[i])) Package(Of(cells[i].ParentAfter, i, true));
                Package(Of(cells[i].After, i, OwnParent(cells[i])));
                if (cells[i].After.ToString().Contains("sr_new")) Package(Of(Table("sr_new"), i));
            }
        }

        Change(c => !c.Stops);
        var clean = Deploy(whatIf: true);
        Change(c => c.Stops);
        var preview = Deploy(whatIf: true, expectSuccess: false);

        string[] NamedBy(DeployResult run, params string[] actions) => cells.Where((_, i) => run.Audit.Any(r => actions.Contains(r.Action)
            && Bare(r.ObjectName).Split('.').Any(part => part == $"sr_t{i:00}" || part == $"sr_parent{i:00}"))).Select(c => c.Name).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(NamedBy(clean, "wouldFail", "wouldRefuse"), Is.Empty, "the deploy makes these changes");
            Assert.That(NamedBy(preview, "wouldFail", "wouldRefuse"), Is.EquivalentTo(cells.Where(c => c.Stops).Select(c => c.Name)), "the deploy stops at these" + preview.Failure?.Error);
            Assert.That(NamedBy(preview, "wouldRefuse"), Is.EquivalentTo(cells.Where(c => c.Stops && WhateverTheRows(c)).Select(c => c.Name)), "no row changes these");
            Assert.That(preview.Failure != null, Is.EqualTo(cells.Exists(c => c.Stops && WhateverTheRows(c))), "only they end the preview with an error");
            Assert.That(preview.Log.Where(l => l.Contains("was not checked")), Is.Empty);
        });

        for (var i = 0; i < cells.Count; i++)
            if (cells[i].Stops) Before(i);
        Deploy();
    }
}
