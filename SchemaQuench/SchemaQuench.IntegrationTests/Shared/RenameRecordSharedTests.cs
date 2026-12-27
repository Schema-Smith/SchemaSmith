// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// #781: a table or column renamed through OldName deployed correctly but was recorded nowhere, and a preview, which only
/// prints the rename, planned a create of the new name and a drop of the old one. Each rename now writes an audit row,
/// wouldRename or renamed, naming the new name and the old one, and a preview plans what the deploy then does.
/// </summary>
[NonParallelizable]
public abstract class RenameRecordSharedTests : ObjectScriptDeployFixture
{
    private bool IsSqlServer => Platform.GetBasePlatform() == Platform.SqlServer;
    private bool IsPostgreSql => Platform.GetBasePlatform() == Platform.PostgreSQL;

    private string Qualified(string table) => IsSqlServer ? $"dbo.{table}" : IsPostgreSql ? $"public.{table}" : $"`{MainDb}`.{table}";
    private string FileName(string table) => IsSqlServer ? $"dbo.{table}.json" : IsPostgreSql ? $"public.{table}.json" : $"{table}.json";

    private string Json(string table, string oldTable, string column, string oldColumn, string columnType = null, bool indexTheColumn = false)
    {
        var type = IsPostgreSql ? "integer" : "INT";
        columnType ??= type;
        string N(string name) => IsSqlServer ? $"[{name}]" : name;
        var schema = IsSqlServer ? "\"Schema\": \"[dbo]\", " : IsPostgreSql ? "\"Schema\": \"public\", " : "";
        var oldTableProp = oldTable == null ? "" : $", \"OldName\": \"{N(oldTable)}\"";
        var oldColumnProp = oldColumn == null ? "" : $", \"OldName\": \"{N(oldColumn)}\"";
        var pk = IsSqlServer ? $"[PK_{table}]" : IsPostgreSql ? $"pk_{table}" : "PRIMARY";
        return $"{{ {schema}\"Name\": \"{N(table)}\"{oldTableProp}, \"Columns\": [ "
               + $"{{ \"Name\": \"{N("id")}\", \"DataType\": \"{type}\", \"Nullable\": false }}, "
               + $"{{ \"Name\": \"{N(column)}\"{oldColumnProp}, \"DataType\": \"{columnType}\", \"Nullable\": true }} ], "
               + $"\"Indexes\": [ {{ \"Name\": \"{pk}\", \"PrimaryKey\": true, \"Unique\": true, \"IndexColumns\": \"{N("id")}\" }}"
               + (indexTheColumn ? $", {{ \"Name\": \"{N("ix_rn_col")}\", \"IndexColumns\": \"{N(column)}, {N("id")}\" }}" : "")
               + " ] }";
    }

    [SetUp]
    [TearDown]
    public void DropTheTables()
    {
        Exec($"DROP TABLE IF EXISTS {Qualified("rn_t")}");
        Exec($"DROP TABLE IF EXISTS {Qualified("rn_t2")}");
    }

    private static string Bare(string name) => (name ?? "").Replace("[", "").Replace("]", "").Replace("\"", "").Replace("`", "");

    [Test]
    public void AColumnRename_IsRecordedAsWouldRenameInAPreview_AndRenamedByTheDeploy()
    {
        WritePackage("");
        WriteFile("Tables", FileName("rn_t"), Json("rn_t", null, "a", null));
        Deploy();

        WriteFile("Tables", FileName("rn_t"), Json("rn_t", null, "b", "a"));
        var preview = Deploy(whatIf: true);
        var deploy = Deploy();

        Assert.Multiple(() =>
        {
            var would = preview.Audit.Where(r => r.ObjectType == "column" && r.Action == "wouldRename").ToList();
            Assert.That(would.Select(r => Bare(r.ObjectName)), Has.Some.EndsWith("rn_t.b"), "the preview records the rename");
            Assert.That(would.Select(r => Bare(r.Detail)), Has.Some.EndsWith("rn_t.a"), "with the old name");
            var done = deploy.Audit.Where(r => r.ObjectType == "column" && r.Action == "renamed").ToList();
            Assert.That(done.Select(r => Bare(r.ObjectName)), Has.Some.EndsWith("rn_t.b"), "the deploy records the rename");
            Assert.That(done.Select(r => Bare(r.Detail)), Has.Some.EndsWith("rn_t.a"));
        });
    }

    // The preview reads the column list with the old name put back, and took "ordr date" for "ordr" with an option after it.
    [Test]
    public void AColumnRename_InAPreview_LeavesTheIndexOnAColumnWhoseNameStartsWithIt()
    {
        string With(string column, string old)
        {
            var json = Newtonsoft.Json.Linq.JObject.Parse(Json("rn_t", null, column, old, indexTheColumn: true));
            var other = (Newtonsoft.Json.Linq.JObject)json["Columns"]![1]!.DeepClone();
            other.Remove("OldName");
            other["Name"] = IsSqlServer ? "[ordr date]" : "ordr date";
            ((Newtonsoft.Json.Linq.JArray)json["Columns"]).Add(other);
            json["Indexes"]![1]!["IndexColumns"] = IsSqlServer ? "[ordr date]" : Platform == Schema.Domain.Platform.PostgreSQL ? "\"ordr date\"" : "`ordr date`";
            return json.ToString();
        }
        WritePackage("");
        WriteFile("Tables", FileName("rn_t"), With("ord", null));
        Deploy();

        WriteFile("Tables", FileName("rn_t"), With("ordr", "ord"));
        var preview = Deploy(whatIf: true);
        Deploy();

        Assert.That(preview.Audit.Where(r => r.ObjectType == "column").Select(r => r.Action), Is.EqualTo(new[] { "wouldRename" }), "setup: the column is renamed");
        Assert.That(preview.Audit.Where(r => r.ObjectType == "index").Select(r => $"{r.Action} {r.ObjectName}"), Is.Empty, "its neighbour's index is unchanged");
    }

    [Test]
    public void ATableRename_IsRecordedAsWouldRenameInAPreview_AndRenamedByTheDeploy()
    {
        WritePackage("");
        WriteFile("Tables", FileName("rn_t"), Json("rn_t", null, "a", null));
        Deploy();

        System.IO.File.Delete(System.IO.Path.Join(TemplateDir, "Tables", FileName("rn_t")));
        WriteFile("Tables", FileName("rn_t2"), Json("rn_t2", "rn_t", "a", null));
        var preview = Deploy(whatIf: true);
        var deploy = Deploy();

        Assert.Multiple(() =>
        {
            var would = preview.Audit.Where(r => r.ObjectType == "table" && r.Action == "wouldRename").ToList();
            Assert.That(would.Select(r => Bare(r.ObjectName)), Has.Some.EndsWith("rn_t2"), "the preview records the rename");
            Assert.That(would.Select(r => Bare(r.Detail)), Has.Some.EndsWith("rn_t"), "with the old name");
            var done = deploy.Audit.Where(r => r.ObjectType == "table" && r.Action == "renamed").ToList();
            Assert.That(done.Select(r => Bare(r.ObjectName)), Has.Some.EndsWith("rn_t2"), "the deploy records the rename");
        });
    }

    // A preview plans what the deploy then does: the same objects, the same actions, and no drop or create for a rename,
    // so a destructive-change policy of fail lets the preview and the deploy through.
    private static readonly System.Collections.Generic.Dictionary<string, string> FailOnDestructive = new() { ["Target:DestructiveChangePolicy"] = "fail" };

    private static readonly System.Collections.Generic.Dictionary<string, string> PastTense = new()
    {
        ["wouldCreate"] = "created", ["wouldModify"] = "modified", ["wouldDrop"] = "dropped", ["wouldRename"] = "renamed",
        ["wouldRebuild"] = "rebuilt", ["wouldReapply"] = "reapplied", ["wouldResign"] = "resigned",
    };

    private static string[] Plan(DeployResult result, bool preview) => result.Audit
        .Where(r => preview ? PastTense.ContainsKey(r.Action) : PastTense.ContainsValue(r.Action))
        .Select(r => $"{r.ObjectType} {Bare(r.ObjectName)} {(preview ? PastTense[r.Action] : r.Action)}")
        .OrderBy(s => s, System.StringComparer.Ordinal).ToArray();

    [Test]
    public void AColumnRenameWithATypeChange_PreviewsAsTheDeployRuns_WithNoDropOrCreate()
    {
        WritePackage("");
        WriteFile("Tables", FileName("rn_t"), Json("rn_t", null, "a", null));
        Deploy();

        WriteFile("Tables", FileName("rn_t"), Json("rn_t", null, "b", "a", IsPostgreSql ? "bigint" : "BIGINT"));
        var preview = Deploy(whatIf: true, settings: FailOnDestructive);
        var deploy = Deploy(settings: FailOnDestructive);

        Assert.Multiple(() =>
        {
            Assert.That(Plan(preview, true), Has.None.Contains(" dropped").And.None.Contains(" created"), "no drop or create in the preview");
            Assert.That(Plan(preview, true), Has.Some.Match(@"^column \S*rn_t\.b modified$"), "the preview shows the type change on the renamed column");
            Assert.That(Plan(preview, true), Is.EqualTo(Plan(deploy, false)), "the preview plans what the deploy does");
        });
    }

    [Test]
    public void AColumnRenameUnderAnIndex_PreviewsAsTheDeployRuns()
    {
        WritePackage("");
        WriteFile("Tables", FileName("rn_t"), Json("rn_t", null, "a", null, indexTheColumn: true));
        Deploy();

        WriteFile("Tables", FileName("rn_t"), Json("rn_t", null, "b", "a", indexTheColumn: true));
        var preview = Deploy(whatIf: true, settings: FailOnDestructive);
        var deploy = Deploy(settings: FailOnDestructive);

        Assert.That(Plan(preview, true), Is.EqualTo(Plan(deploy, false)), "the preview plans what the deploy does");
    }

    // A table the package once owned under the new name, dropped by hand, leaves what SchemaSmith recorded about it; a
    // rename onto that name must replace the record, not collide with it.
    [Test]
    public void ARenameOntoTheNameOfATableDroppedByHand_Deploys()
    {
        WritePackage("");
        WriteFile("Tables", FileName("rn_t2"), Json("rn_t2", null, "a", null));
        Deploy();
        Exec($"DROP TABLE {Qualified("rn_t2")}");

        System.IO.File.Delete(System.IO.Path.Join(TemplateDir, "Tables", FileName("rn_t2")));
        WriteFile("Tables", FileName("rn_t"), Json("rn_t", null, "a", null));
        Deploy();

        System.IO.File.Delete(System.IO.Path.Join(TemplateDir, "Tables", FileName("rn_t")));
        WriteFile("Tables", FileName("rn_t2"), Json("rn_t2", "rn_t", "a", null));
        var deploy = Deploy();

        Assert.That(deploy.Audit.Where(r => r.ObjectType == "table" && r.Action == "renamed").Select(r => Bare(r.ObjectName)), Has.Some.EndsWith("rn_t2"));
    }

    [Test]
    public void ATableRename_PreviewsAsTheDeployRuns_WithNoDropOrCreate()
    {
        WritePackage("");
        WriteFile("Tables", FileName("rn_t"), Json("rn_t", null, "a", null));
        Deploy();

        System.IO.File.Delete(System.IO.Path.Join(TemplateDir, "Tables", FileName("rn_t")));
        WriteFile("Tables", FileName("rn_t2"), Json("rn_t2", "rn_t", "a", null));
        var preview = Deploy(whatIf: true, dropRemovedTables: true, settings: FailOnDestructive);
        var deploy = Deploy(dropRemovedTables: true, settings: FailOnDestructive);

        Assert.Multiple(() =>
        {
            Assert.That(Plan(preview, true), Has.None.Contains(" dropped").And.None.Contains(" created"), "no drop or create in the preview");
            Assert.That(Plan(preview, true), Is.EqualTo(Plan(deploy, false)), "the preview plans what the deploy does");
        });
    }
}
