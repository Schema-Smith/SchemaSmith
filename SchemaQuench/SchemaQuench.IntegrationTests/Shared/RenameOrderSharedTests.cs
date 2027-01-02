// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// Renames that touch each other in one deploy. A chain (a to b while b becomes c) was decided from the names as they stood,
/// so the rename onto a name still in use was skipped, and the table or column left under its old name was then dropped as
/// undeclared, with its rows. A name a rename frees and the package declares again was created only by the next deploy.
/// </summary>
[NonParallelizable]
public abstract class RenameOrderSharedTests : ObjectScriptDeployFixture
{
    private bool IsSqlServer => Platform.GetBasePlatform() == Platform.SqlServer;
    private bool IsPostgreSql => Platform.GetBasePlatform() == Platform.PostgreSQL;

    private static readonly string[] Names = ["ro_child", "ro_a", "ro_b", "ro_c", "ro_d"];

    protected string Qualified(string table) => IsSqlServer ? $"dbo.{table}" : IsPostgreSql ? $"public.{table}" : $"`{MainDb}`.{table}";
    private string FileName(string table) => IsSqlServer ? $"dbo.{table}.json" : IsPostgreSql ? $"public.{table}.json" : $"{table}.json";
    private string N(string name) => IsSqlServer ? $"[{name}]" : name;
    private string Integer => IsPostgreSql ? "integer" : "INT";

    protected string Column(string name, string old = null) =>
        $"{{ \"Name\": \"{N(name)}\"{(old == null ? "" : $", \"OldName\": \"{N(old)}\"")}, \"DataType\": \"{Integer}\", \"Nullable\": true }}";

    private static string Bare(string name) => (name ?? "").Replace("[", "").Replace("]", "").Replace("\"", "").Replace("`", "");

    protected string Table(string table, string old = null, string[] columns = null, string[] indexed = null)
    {
        var schema = IsSqlServer ? "\"Schema\": \"[dbo]\", " : IsPostgreSql ? "\"Schema\": \"public\", " : "";
        var pk = IsSqlServer ? $"[PK_{table}]" : IsPostgreSql ? $"pk_{table}" : "PRIMARY";
        var indexes = (indexed ?? []).Select(c => $", {{ \"Name\": \"{N($"ix_{table}_{c}")}\", \"IndexColumns\": \"{N(c)}\" }}");
        return $"{{ {schema}\"Name\": \"{N(table)}\"{(old == null ? "" : $", \"OldName\": \"{N(old)}\"")}, \"Columns\": [ "
               + $"{{ \"Name\": \"{N("id")}\", \"DataType\": \"{Integer}\", \"Nullable\": false }}"
               + string.Concat((columns ?? []).Select(c => ", " + c)) + " ], "
               + $"\"Indexes\": [ {{ \"Name\": \"{pk}\", \"PrimaryKey\": true, \"Unique\": true, \"IndexColumns\": \"{N("id")}\" }}{string.Concat(indexes)} ] }}";
    }

    private string WithKeysNamedAfter(string table, string old, string parent)
    {
        var json = Newtonsoft.Json.Linq.JObject.Parse(Table(table, old, [Column("p")], ["p"]));
        var related = IsSqlServer ? "\"RelatedTableSchema\": \"[dbo]\", " : IsPostgreSql ? "\"RelatedTableSchema\": \"public\", " : "";
        json["ForeignKeys"] = Newtonsoft.Json.Linq.JArray.Parse($"[ {{ \"Name\": \"{N($"fk_{table}")}\", \"Columns\": \"{N("p")}\", {related}\"RelatedTable\": \"{N(parent)}\", \"RelatedColumns\": \"{N("id")}\" }} ]");
        json["CheckConstraints"] = Newtonsoft.Json.Linq.JArray.Parse($"[ {{ \"Name\": \"{N($"ck_{table}")}\", \"Expression\": \"{N("p")} > 0\" }} ]");
        return json.ToString();
    }

    protected void Package(params (string Name, string Json)[] tables)
    {
        foreach (var name in Names) File.Delete(Path.Join(TemplateDir, "Tables", FileName(name)));
        foreach (var (name, json) in tables) WriteFile("Tables", FileName(name), json);
    }

    [SetUp]
    [TearDown]
    public void DropTheTables()
    {
        foreach (var name in new[] { "ro_child", "ro_c", "ro_b", "ro_a" }) Exec($"DROP TABLE IF EXISTS {Qualified(name)}");
        foreach (var name in Names) Exec($"DROP TABLE IF EXISTS {Qualified(name)}");
    }

    private static readonly Dictionary<string, string> PastTense = new()
    {
        ["wouldCreate"] = "created", ["wouldModify"] = "modified", ["wouldDrop"] = "dropped", ["wouldRename"] = "renamed",
        ["wouldRebuild"] = "rebuilt", ["wouldReapply"] = "reapplied",
    };

    protected static string[] Plan(DeployResult result, bool preview) => result.Audit
        .Where(r => preview ? PastTense.ContainsKey(r.Action) : PastTense.ContainsValue(r.Action))
        .Select(r => $"{r.ObjectType} {Bare(r.ObjectName)} {(preview ? PastTense[r.Action] : r.Action)}"
                     + (r.Action is "renamed" or "wouldRename" ? $" from {Bare(r.Detail)}" : ""))
        .OrderBy(s => s, StringComparer.Ordinal).ToArray();

    private void PreviewDeployAndSettle(Func<string> state, string expected)
    {
        var before = state();
        var preview = Deploy(whatIf: true, dropRemovedTables: true);
        Assert.That(state(), Is.EqualTo(before), "the preview changes nothing");
        var deploy = Deploy(dropRemovedTables: true);
        Assert.Multiple(() =>
        {
            Assert.That(state(), Is.EqualTo(expected), "every value is under its new name");
            Assert.That(deploy.Audit.Where(r => r.Action == "destructive").Select(r => r.ObjectName), Is.Empty, "nothing is dropped");
            Assert.That(Plan(preview, true), Is.EqualTo(Plan(deploy, false)), "the preview lists what the deploy does");
            Assert.That(preview.Log, Has.None.Contains("new:"), "the log has the declared names");
        });
        var again = Deploy(dropRemovedTables: true);
        Assert.Multiple(() =>
        {
            Assert.That(Plan(again, false), Is.Empty, "the next deploy has nothing to do");
            Assert.That(state(), Is.EqualTo(expected));
        });
    }

    protected string TableRows(params string[] tables) =>
        string.Join(" ", tables.Select(t => $"{t}={(TableExists(t) ? Scalar($"SELECT MAX(id) FROM {Qualified(t)}") is { } v and not DBNull ? v.ToString() : "empty" : "none")}"));

    private bool TableExists(string table) => Convert.ToInt64(Scalar(
        $"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = '{table}' AND TABLE_SCHEMA = '{(IsSqlServer ? "dbo" : IsPostgreSql ? "public" : MainDb)}'")) == 1;

    protected string ColumnValues(string table, params string[] columns) =>
        string.Join(" ", columns.Select(c => $"{c}={(ColumnExists(table, c) ? Scalar($"SELECT MAX({c}) FROM {Qualified(table)}") is { } v and not DBNull ? v.ToString() : "empty" : "none")}"));

    private bool ColumnExists(string table, string column) => Convert.ToInt64(Scalar(
        $"SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = '{table}' AND COLUMN_NAME = '{column}' AND TABLE_SCHEMA = '{(IsSqlServer ? "dbo" : IsPostgreSql ? "public" : MainDb)}'")) == 1;

    // Both directions, so the far rename is listed after the near one and before it.
    [TestCase("ro_a", "ro_b", "ro_c")]
    [TestCase("ro_c", "ro_b", "ro_a")]
    public void TablesRenamedInAChain_KeepTheirRows(string first, string second, string third)
    {
        WritePackage("");
        Package((first, Table(first)), (second, Table(second)));
        Deploy();
        Exec($"INSERT INTO {Qualified(first)} (id) VALUES (10)");
        Exec($"INSERT INTO {Qualified(second)} (id) VALUES (20)");

        Package((second, Table(second, first)), (third, Table(third, second)));

        PreviewDeployAndSettle(() => TableRows(first, second, third), $"{first}=none {second}=10 {third}=20");
    }

    [Test]
    public void ThreeTablesRenamedInAChain_KeepTheirRows()
    {
        WritePackage("");
        Package(("ro_a", Table("ro_a")), ("ro_b", Table("ro_b")), ("ro_c", Table("ro_c")));
        Deploy();
        Exec($"INSERT INTO {Qualified("ro_a")} (id) VALUES (10)");
        Exec($"INSERT INTO {Qualified("ro_b")} (id) VALUES (20)");
        Exec($"INSERT INTO {Qualified("ro_c")} (id) VALUES (30)");

        Package(("ro_b", Table("ro_b", "ro_a")), ("ro_c", Table("ro_c", "ro_b")), ("ro_d", Table("ro_d", "ro_c")));

        PreviewDeployAndSettle(() => TableRows("ro_a", "ro_b", "ro_c", "ro_d"), "ro_a=none ro_b=10 ro_c=20 ro_d=30");
    }

    // Keys and checks are usually named after their table, so their names chain too, and a key another table references
    // cannot be dropped to take its new name.
    [Test]
    public void TablesRenamedInAChain_WithKeysNamedAfterThem_KeepTheirRowsAndTheirKeys()
    {
        WritePackage("");
        Package(("ro_d", Table("ro_d")), ("ro_a", WithKeysNamedAfter("ro_a", null, "ro_d")), ("ro_b", WithKeysNamedAfter("ro_b", null, "ro_d")), ("ro_child", WithKeysNamedAfter("ro_child", null, "ro_a")));
        Deploy();
        Exec($"INSERT INTO {Qualified("ro_d")} (id) VALUES (1)");
        Exec($"INSERT INTO {Qualified("ro_a")} (id, p) VALUES (10, 1)");
        Exec($"INSERT INTO {Qualified("ro_b")} (id, p) VALUES (20, 1)");
        Exec($"INSERT INTO {Qualified("ro_child")} (id, p) VALUES (40, 10)");

        Package(("ro_d", Table("ro_d")), ("ro_b", WithKeysNamedAfter("ro_b", "ro_a", "ro_d")), ("ro_c", WithKeysNamedAfter("ro_c", "ro_b", "ro_d")), ("ro_child", WithKeysNamedAfter("ro_child", null, "ro_b")));

        PreviewDeployAndSettle(() => TableRows("ro_a", "ro_b", "ro_c", "ro_child"), "ro_a=none ro_b=10 ro_c=20 ro_child=40");
        Assert.Multiple(() =>
        {
            foreach (var table in new[] { "ro_b", "ro_c" })
                Assert.Catch(() => Exec($"INSERT INTO {Qualified(table)} (id, p) VALUES (99, 7)"), $"{table}'s foreign key is in force");
            Assert.Catch(() => Exec($"INSERT INTO {Qualified("ro_child")} (id, p) VALUES (99, 20)"), "the child's key follows the table it pointed at");
        });
    }

    // The other way to write the same chain: each key keeps its name and goes with its rows.
    [Test]
    public void TablesRenamedInAChain_WithKeysThatKeepTheirNames_KeepTheirRows()
    {
        if (!IsSqlServer && !IsPostgreSql) Assert.Ignore("A primary key has no name of its own on MySQL and MariaDB.");
        static string Keyed(string json, string table, string key) => json.Replace($"pk_{table}", key).Replace($"PK_{table}", key);
        WritePackage("");
        Package(("ro_a", Keyed(Table("ro_a"), "ro_a", "ro_key_one")), ("ro_b", Keyed(Table("ro_b"), "ro_b", "ro_key_two")));
        Deploy();
        Exec($"INSERT INTO {Qualified("ro_a")} (id) VALUES (10)");
        Exec($"INSERT INTO {Qualified("ro_b")} (id) VALUES (20)");

        Package(("ro_b", Keyed(Table("ro_b", "ro_a"), "ro_b", "ro_key_one")), ("ro_c", Keyed(Table("ro_c", "ro_b"), "ro_c", "ro_key_two")));

        PreviewDeployAndSettle(() => TableRows("ro_a", "ro_b", "ro_c"), "ro_a=none ro_b=10 ro_c=20");
    }

    [Test]
    public void AChainOfTablesAndColumns_LosesNothing_SoFailLetsItThrough()
    {
        WritePackage("");
        Package(("ro_a", Table("ro_a", columns: [Column("a"), Column("b")])), ("ro_b", Table("ro_b")));
        Deploy();
        Exec($"INSERT INTO {Qualified("ro_a")} (id, a, b) VALUES (10, 1, 2)");
        Exec($"INSERT INTO {Qualified("ro_b")} (id) VALUES (20)");

        Package(("ro_b", Table("ro_b", "ro_a", columns: [Column("b", "a"), Column("c", "b")])), ("ro_c", Table("ro_c", "ro_b")));
        var fail = new Dictionary<string, string> { ["Target:DestructiveChangePolicy"] = "fail" };
        Deploy(whatIf: true, dropRemovedTables: true, settings: fail);
        Deploy(dropRemovedTables: true, settings: fail);

        Assert.That(TableRows("ro_a", "ro_b", "ro_c"), Is.EqualTo("ro_a=none ro_b=10 ro_c=20"));
        Assert.That(ColumnValues("ro_b", "a", "b", "c"), Is.EqualTo("a=none b=1 c=2"));
    }

    // On MySQL and MariaDB a key's name is one to a database, and so is a check's on MySQL.
    [Test]
    public void AKeyAndACheckThatMoveToAnotherTable_DeployAsThePreviewSays()
    {
        WritePackage("");
        string With(string table, bool named)
        {
            var json = Newtonsoft.Json.Linq.JObject.Parse(WithKeysNamedAfter(table, null, "ro_d"));
            if (!named) { json.Remove("ForeignKeys"); json.Remove("CheckConstraints"); return json.ToString(); }
            json["ForeignKeys"]![0]!["Name"] = N("fk_ro_moves");
            json["CheckConstraints"]![0]!["Name"] = N("ck_ro_moves");
            return json.ToString();
        }
        Package(("ro_d", Table("ro_d")), ("ro_a", With("ro_a", true)), ("ro_b", With("ro_b", false)));
        Deploy();
        Package(("ro_d", Table("ro_d")), ("ro_a", With("ro_a", false)), ("ro_b", With("ro_b", true)));

        PreviewDeployAndSettle(() => TableRows("ro_a", "ro_b"), "ro_a=empty ro_b=empty");
        Exec($"INSERT INTO {Qualified("ro_a")} (id, p) VALUES (1, 7)");
        Assert.Catch(() => Exec($"INSERT INTO {Qualified("ro_b")} (id, p) VALUES (1, 7)"), "the key is on the other table now");
    }

    [Test]
    public void ATableRenamed_WithItsOldNameDeclaredAgain_IsRenamedAndCreatedInOneDeploy()
    {
        WritePackage("");
        Package(("ro_a", Table("ro_a", columns: [Column("v")], indexed: ["v"])));
        Deploy();
        Exec($"INSERT INTO {Qualified("ro_a")} (id, v) VALUES (10, 1)");

        Package(("ro_a", Table("ro_a", columns: [Column("v"), Column("w")], indexed: ["v", "w"])), ("ro_b", Table("ro_b", "ro_a", columns: [Column("v")], indexed: ["v"])));

        PreviewDeployAndSettle(() => TableRows("ro_a", "ro_b"), "ro_a=empty ro_b=10");
        Assert.That(ColumnValues("ro_a", "v", "w"), Is.EqualTo("v=empty w=empty"), "the new table has its own columns");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ColumnsRenamedInAChain_KeepTheirValues(bool farRenameListedFirst)
    {
        WritePackage("");
        Package(("ro_a", Table("ro_a", columns: [Column("a"), Column("b")], indexed: ["a", "b"])));
        Deploy();
        Exec($"INSERT INTO {Qualified("ro_a")} (id, a, b) VALUES (1, 10, 20)");

        string[] renamed = [Column("b", "a"), Column("c", "b")];
        if (farRenameListedFirst) Array.Reverse(renamed);
        Package(("ro_a", Table("ro_a", columns: renamed, indexed: ["b", "c"])));

        PreviewDeployAndSettle(() => ColumnValues("ro_a", "a", "b", "c"), "a=none b=10 c=20");
    }

    [Test]
    public void AColumnRenamed_WithItsOldNameDeclaredAgain_IsRenamedAndAddedInOneDeploy()
    {
        WritePackage("");
        Package(("ro_a", Table("ro_a", columns: [Column("v")], indexed: ["v"])));
        Deploy();
        Exec($"INSERT INTO {Qualified("ro_a")} (id, v) VALUES (1, 10)");

        Package(("ro_a", Table("ro_a", columns: [Column("v_old", "v"), Column("v")], indexed: ["v_old", "v"])));

        PreviewDeployAndSettle(() => ColumnValues("ro_a", "v", "v_old"), "v=empty v_old=10");
    }

    [Test]
    public void AChainOfTables_WithAChainOfColumnsInsideOne_KeepsEveryValue()
    {
        WritePackage("");
        Package(("ro_a", Table("ro_a", columns: [Column("a"), Column("b")])), ("ro_b", Table("ro_b")));
        Deploy();
        Exec($"INSERT INTO {Qualified("ro_a")} (id, a, b) VALUES (10, 1, 2)");
        Exec($"INSERT INTO {Qualified("ro_b")} (id) VALUES (20)");

        Package(("ro_b", Table("ro_b", "ro_a", columns: [Column("b", "a"), Column("c", "b")])), ("ro_c", Table("ro_c", "ro_b")));

        PreviewDeployAndSettle(() => TableRows("ro_a", "ro_b", "ro_c"), "ro_a=none ro_b=10 ro_c=20");
        Assert.That(ColumnValues("ro_b", "a", "b", "c"), Is.EqualTo("a=none b=1 c=2"));
    }

    // The renames run before the step that refuses, so the refusal must not say that nothing was altered.
    [Test]
    public void ADropRefusedAfterARename_SaysThatTheRenameStays()
    {
        WritePackage("");
        Package(("ro_a", Table("ro_a", columns: [Column("a"), Column("x")])));
        Deploy();
        Exec($"INSERT INTO {Qualified("ro_a")} (id, a, x) VALUES (10, 1, 2)");

        Package(("ro_b", Table("ro_b", "ro_a", [Column("b", "a")])));
        var refused = Deploy(expectSuccess: false, settings: new Dictionary<string, string> { ["Target:DestructiveChangePolicy"] = "fail" });

        Assert.Multiple(() =>
        {
            Assert.That(refused.Failure?.Error ?? "not refused", Does.Contain("DestructiveChangePolicy is fail").And.Contain("already added or renamed stay"));
            Assert.That(TableRows("ro_a", "ro_b"), Is.EqualTo("ro_a=none ro_b=10"));
            Assert.That(ColumnValues("ro_b", "a", "b", "x"), Is.EqualTo("a=none b=1 x=2"), "the column the package leaves out is still there");
        });
    }

    [Test]
    public void AChainThroughAnotherProductsTable_IsRefusedBeforeAnythingIsRenamed()
    {
        WritePackage("");
        Package(("ro_a", Table("ro_a")), ("ro_b", Table("ro_b")));
        Deploy();
        Exec($"INSERT INTO {Qualified("ro_a")} (id) VALUES (10)");
        Exec($"INSERT INTO {Qualified("ro_b")} (id) VALUES (20)");
        Exec(IsSqlServer ? "EXEC sp_updateextendedproperty N'ProductName', N'AnotherProduct', N'SCHEMA', N'dbo', N'TABLE', N'ro_b'"
            : IsPostgreSql ? "UPDATE \"SchemaSmith\".\"ProductOwnership\" SET \"ProductName\" = 'AnotherProduct' WHERE \"TableName\" = 'ro_b'"
            : "UPDATE SchemaSmith_ProductOwnership SET ProductName = 'AnotherProduct' WHERE ObjectType = 'TABLE' AND ObjectName = 'ro_b'");

        Package(("ro_b", Table("ro_b", "ro_a")), ("ro_c", Table("ro_c", "ro_b")));
        foreach (var whatIf in new[] { true, false })
        {
            var refused = Deploy(whatIf: whatIf, expectSuccess: false);
            Assert.Multiple(() =>
            {
                Assert.That(refused.Log, Has.Some.Contains("owned by"), string.Join(" | ", refused.Log));
                Assert.That(TableRows("ro_a", "ro_b", "ro_c"), Is.EqualTo("ro_a=10 ro_b=20 ro_c=none"));
            });
        }
    }

    [Test]
    public void ARenamedTableThatIsRebuilt_WithItsOldNameDeclaredAgain_KeepsItsRows()
    {
        WritePackage("");
        Package(("ro_a", Table("ro_a", columns: [Column("v")])));
        Deploy();
        Exec($"INSERT INTO {Qualified("ro_a")} (id, v) VALUES (10, 1)");

        var rebuilt = Table("ro_b", "ro_a", [Column("v").Replace($"\"{Integer}\"", "\"BIGINT\"")]).Replace("\"Columns\"", "\"RebuildPolicy\": { \"Mode\": \"ALWAYS\" }, \"Columns\"");
        Package(("ro_a", Table("ro_a", columns: [Column("v")])), ("ro_b", rebuilt));

        PreviewDeployAndSettle(() => TableRows("ro_a", "ro_b"), "ro_a=empty ro_b=10");
        Assert.That(ColumnValues("ro_b", "v"), Is.EqualTo("v=1"));
    }

    [Test]
    public void AGeneratedColumnOverAChainOfRenames_FollowsTheColumnItRead()
    {
        WritePackage("");
        string Generated(string over) => IsSqlServer
            ? $"{{ \"Name\": \"[g]\", \"ComputedExpression\": \"[{over}]*(2)\", \"Persisted\": true }}"
            : $"{{ \"Name\": \"g\", \"DataType\": \"{Integer}\", \"Nullable\": true, \"GenerationExpression\": \"{over} * 2\", \"Generated\": \"{(IsPostgreSql ? "ALWAYS" : "STORED")}\" }}";
        Package(("ro_a", Table("ro_a", columns: [Column("a"), Column("b"), Generated("b")])));
        Deploy();
        Exec($"INSERT INTO {Qualified("ro_a")} (id, a, b) VALUES (1, 10, 20)");

        Package(("ro_a", Table("ro_a", columns: [Column("b", "a"), Column("c", "b"), Generated("c")])));
        Deploy(whatIf: true);
        Deploy();

        Assert.That(ColumnValues("ro_a", "a", "b", "c", "g"), Is.EqualTo("a=none b=10 c=20 g=40"));
        Assert.That(Plan(Deploy(), false), Is.Empty, "the next deploy has nothing to do");
    }

    // What the package leaves out is taken from the live column, which a rename still has under its old name.
    [Test]
    public void ARenamedTable_KeepsWhatItsColumnsLeaveOut()
    {
        if (IsSqlServer) Assert.Ignore("SQL Server settles a computed column's nullability by its expression.");
        WritePackage("");
        string Generated(bool declared) => $"{{ \"Name\": \"g\", \"DataType\": \"{Integer}\"{(declared ? ", \"Nullable\": false" : "")}, \"GenerationExpression\": \"v * 2\", \"Generated\": \"{(IsPostgreSql ? "ALWAYS" : "STORED")}\" }}";
        Package(("ro_a", Table("ro_a", columns: [Column("v"), Generated(true)])));
        Deploy();
        string Nullable(string table) => (string)Scalar($"SELECT IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = '{table}' AND COLUMN_NAME = 'g' AND TABLE_SCHEMA = '{(IsPostgreSql ? "public" : MainDb)}'");
        var before = Nullable("ro_a");

        Package(("ro_b", Table("ro_b", "ro_a", columns: [Column("v"), Generated(false)])));
        var preview = Deploy(whatIf: true);
        var deploy = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Nullable("ro_b"), Is.EqualTo(before));
            Assert.That(Plan(preview, true).Concat(Plan(deploy, false)), Has.None.EndsWith(" modified"), string.Join(" | ", preview.Log));
        });
    }

    // The server stores an expression in its own words, so what was recorded when it was applied has to follow the rename:
    // without it the deploy put each one back again, which the preview did not list.
    [Test]
    public void ARenamedTable_DoesNotPutItsExpressionsBackAgain()
    {
        WritePackage("");
        string Json(string table, string old, string generated, string generatedOld)
        {
            var g = IsSqlServer ? $"{{ \"Name\": \"[{generated}]\", \"ComputedExpression\": \"v * 2\" }}"
                : $"{{ \"Name\": \"{generated}\"{(generatedOld == null ? "" : $", \"OldName\": \"{generatedOld}\"")}, \"DataType\": \"{Integer}\", \"Nullable\": true, \"GenerationExpression\": \"v * 2\", \"Generated\": \"{(IsPostgreSql ? "ALWAYS" : "STORED")}\" }}";
            var json = Newtonsoft.Json.Linq.JObject.Parse(Table(table, old, [IsSqlServer || IsPostgreSql ? Column("v").Replace("\"Nullable\"", "\"Default\": \"(1 + 2)\", \"Nullable\"") : Column("v"), g]));
            json["CheckConstraints"] = Newtonsoft.Json.Linq.JArray.Parse($"[ {{ \"Name\": \"{N("ck_ro_v")}\", \"Expression\": \"v IN (1, 2, 3) AND v < 2 + 5\" }} ]");
            return json.ToString();
        }
        Package(("ro_a", Json("ro_a", null, "g", null)));
        Deploy();

        Package(("ro_b", Json("ro_b", "ro_a", IsSqlServer ? "g" : "g2", "g")));
        var preview = Deploy(whatIf: true);
        var deploy = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Plan(deploy, false), Is.All.Contains(" renamed from "), string.Join(" | ", deploy.Log));
            Assert.That(Plan(preview, true), Is.EqualTo(Plan(deploy, false)), "the preview lists what the deploy does");
        });
    }

    private string Typed(string name, string type, string old = null, string gate = null) =>
        $"{{ \"Name\": \"{N(name)}\"{(old == null ? "" : $", \"OldName\": \"{N(old)}\"")}{(gate == null ? "" : $", \"ShouldApplyExpression\": \"{gate}\"")}, \"DataType\": \"{type}\", \"Nullable\": true }}";

    private static string Gated(string table, string gate) => table.Insert(1, $" \"ShouldApplyExpression\": \"{gate}\",");

    // Every column and value of the tables, so an added empty column shows too.
    private string Everything() => string.Join("; ", new[] { "ro_a", "ro_b", "ro_c" }.Where(TableExists)
        .Select(t => $"{t}: {TableRows(t)} {ColumnValues(t, "a", "b", "c", "x", "y")}"));

    private void AssertRefused(params string[] names)
    {
        var before = Everything();
        foreach (var whatIf in new[] { true, false })
        {
            var run = Deploy(whatIf: whatIf, expectSuccess: false, dropRemovedTables: true);
            var said = string.Join("\n", run.Log.Where(l => l != null).Append(run.Failure?.Error));
            Assert.Multiple(() =>
            {
                Assert.That(run.Failure, Is.Not.Null, $"refused, preview {whatIf}: {run.DescribeAudit()}");
                Assert.That(Everything(), Is.EqualTo(before), "nothing is changed");
                Assert.That(run.Audit.Where(r => r.Action is not "notChecked"), Is.Empty, run.DescribeAudit());
                Assert.That(said, Does.Contain("circle").And.Contain("third name").And.Contain("take the OldName entries out"));
                foreach (var name in names) Assert.That(said.Replace("[", "").Replace("]", "").Replace("`", ""), Does.Contain(name));
            });
        }
    }

    [Test]
    public void TwoTablesThatExchangeNames_AreRefused_AndKeepTheirValues()
    {
        WritePackage("");
        Package(("ro_a", Table("ro_a", columns: [Column("x")])), ("ro_b", Table("ro_b", columns: [Column("y")])));
        Deploy();
        Exec($"INSERT INTO {Qualified("ro_a")} (id, x) VALUES (10, 1)");
        Exec($"INSERT INTO {Qualified("ro_b")} (id, y) VALUES (20, 2)");

        Package(("ro_a", Table("ro_a", "ro_b", [Column("y")])), ("ro_b", Table("ro_b", "ro_a", [Column("x")])));

        AssertRefused("ro_a from ro_b", "ro_b from ro_a");
    }

    // The values of both convert, so each column would take the other's type and keep its own values, with nothing said.
    [Test]
    public void TwoColumnsThatExchangeNames_AreRefused_AndKeepTheirTypes()
    {
        WritePackage("");
        Package(("ro_a", Table("ro_a", columns: [Typed("a", Integer), Typed("b", "VARCHAR(20)")])));
        Deploy();
        Exec($"INSERT INTO {Qualified("ro_a")} (id, a, b) VALUES (10, 11, '7')");

        Package(("ro_a", Table("ro_a", columns: [Typed("a", "VARCHAR(20)", "b"), Typed("b", Integer, "a")])));

        AssertRefused("ro_a.a from b", "ro_a.b from a");
        var type = Convert.ToString(Scalar($"SELECT MAX(DATA_TYPE) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'ro_a' AND COLUMN_NAME = 'a' AND TABLE_SCHEMA = '{(IsSqlServer ? "dbo" : IsPostgreSql ? "public" : MainDb)}'"));
        Assert.That(type, Is.EqualTo(Integer).IgnoreCase);
    }

    [Test]
    public void ThreeNamesInACircle_AreRefused()
    {
        WritePackage("");
        Package(("ro_a", Table("ro_a")), ("ro_b", Table("ro_b")), ("ro_c", Table("ro_c", columns: [Column("a"), Column("b"), Column("c")])));
        Deploy();

        Package(("ro_a", Table("ro_a", "ro_c")), ("ro_b", Table("ro_b", "ro_a")), ("ro_c", Table("ro_c", "ro_b")));
        AssertRefused("ro_a from ro_c", "ro_b from ro_a", "ro_c from ro_b");

        Package(("ro_a", Table("ro_a")), ("ro_b", Table("ro_b")), ("ro_c", Table("ro_c", columns: [Column("a", "c"), Column("b", "a"), Column("c", "b")])));
        AssertRefused("ro_c.a from c", "ro_c.b from a", "ro_c.c from b");
    }

    // The first deploy would pass, and the second find both names there.
    [Test]
    public void ACircleOfNamesTheDatabaseDoesNotHave_IsRefusedToo()
    {
        WritePackage("");
        Package(("ro_a", Table("ro_a", "ro_b", [Column("x")])), ("ro_b", Table("ro_b", "ro_a", [Column("y")])));
        AssertRefused("ro_a from ro_b", "ro_b from ro_a");

        Package(("ro_a", Table("ro_a", columns: [Column("a", "b"), Column("b", "a")])));
        AssertRefused("ro_a.a from b", "ro_a.b from a");
    }

    // Renames that only lead into the circle, or a table whose own name is its OldName, are no part of it.
    [Test]
    public void OnlyTheNamesOfTheCircleAreNamed()
    {
        WritePackage("");
        Package(("ro_a", Table("ro_a", "ro_b")), ("ro_b", Table("ro_b", "ro_a")), ("ro_c", Table("ro_c", "ro_a")), ("ro_d", Table("ro_d", "ro_c")), ("ro_child", Table("ro_child", "ro_child")));

        var run = Deploy(whatIf: true, expectSuccess: false);

        Assert.That(run.Failure?.Error + string.Join("\n", run.Log), Does.Contain("circle").And.Not.Contain("ro_c from").And.Not.Contain("ro_c] from").And.Not.Contain("ro_d from").And.Not.Contain("ro_d] from").And.Not.Contain("ro_child from").And.Not.Contain("ro_child] from"));
    }

    [Test]
    public void ACircleThatAnExpressionOpens_IsDeployed()
    {
        WritePackage("");
        Package(("ro_a", Table("ro_a", columns: [Typed("a", Integer)])));
        Deploy();
        Exec($"INSERT INTO {Qualified("ro_a")} (id, a) VALUES (10, 11)");

        Package(("ro_a", Gated(Table("ro_a", "ro_b"), "1 = 0")), ("ro_b", Table("ro_b", "ro_a", [Typed("a", Integer, "b", "1 = 0"), Typed("b", Integer, "a")])));

        PreviewDeployAndSettle(() => $"{TableRows("ro_a", "ro_b")} {(TableExists("ro_b") ? ColumnValues("ro_b", "a", "b") : ColumnValues("ro_a", "a", "b"))}", "ro_a=none ro_b=10 a=none b=11");
    }

    [Test]
    public void TheWaysOutOfACircle_KeepEveryValue()
    {
        WritePackage("");
        Package(("ro_a", Table("ro_a", columns: [Column("x")])), ("ro_b", Table("ro_b", columns: [Column("y")])));
        Deploy();
        Exec($"INSERT INTO {Qualified("ro_a")} (id, x) VALUES (10, 1)");
        Exec($"INSERT INTO {Qualified("ro_b")} (id, y) VALUES (20, 2)");

        Package(("ro_c", Table("ro_c", "ro_a", [Column("x")])), ("ro_b", Table("ro_b", columns: [Column("y")])));
        Deploy(dropRemovedTables: true);
        Package(("ro_a", Table("ro_a", "ro_b", [Column("y")])), ("ro_b", Table("ro_b", "ro_c", [Column("x")])));
        PreviewDeployAndSettle(Everything, "ro_a: ro_a=20 a=none b=none c=none x=none y=2; ro_b: ro_b=10 a=none b=none c=none x=1 y=none");

        // The names are right now. A package that still says they exchange is refused until the entries are out.
        Package(("ro_a", Table("ro_a", "ro_b", [Column("y")])), ("ro_b", Table("ro_b", "ro_a", [Column("x")])));
        AssertRefused("ro_a from ro_b", "ro_b from ro_a");
        Package(("ro_a", Table("ro_a", columns: [Column("y")])), ("ro_b", Table("ro_b", columns: [Column("x")])));
        PreviewDeployAndSettle(Everything, "ro_a: ro_a=20 a=none b=none c=none x=none y=2; ro_b: ro_b=10 a=none b=none c=none x=1 y=none");
    }

    [Test]
    public void ACircle_EndsThePreviewAndTheDeployWithExitCode2()
    {
        WritePackage("");
        Package(("ro_a", Table("ro_a", "ro_b")), ("ro_b", Table("ro_b", "ro_a")));
        Assert.That((RunDrift("--WhatIf").ExitCode, RunDrift("").ExitCode), Is.EqualTo((2, 2)));
    }
}
