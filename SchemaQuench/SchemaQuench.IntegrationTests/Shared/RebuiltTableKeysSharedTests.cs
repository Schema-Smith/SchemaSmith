// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A rebuilt table has the keys, checks and own foreign keys of the old one from the moment it is in place, so a row that
/// breaks one is refused while the deploy still runs. What the package changes or removes is changed or removed afterwards.
/// </summary>
public abstract class RebuiltTableKeysSharedTests : ObjectScriptDeployFixture
{
    protected const string Parent = "rbk_p", Table = "rbk_t", Accepted = "rbk_accepted";
    private const string Folders = """{ "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""";
    private string DeclaredIndexes => $$"""
        { "Name": "ux_rbk_code", "Unique": true, "IndexColumns": "code" }, { "Name": "uq_rbk_tag", "Unique": true, "UniqueConstraint": true, "IndexColumns": "{{ConstraintColumns}}" }
        """;
    protected virtual string ConstraintColumns => "tag DESC";
    protected virtual string PriceCheck => """, "CheckExpression": "price > 0" """;
    protected virtual string CheckConstraints => """{ "Name": "ck_rbk_qty", "Expression": "qty > 0" }""";
    /// <summary>False on a server that has no check constraints.</summary>
    protected virtual bool HasChecks => true;
    protected virtual string InThisDatabase => "";
    /// <summary>More columns for the next <see cref="Declare"/>, each followed by a comma.</summary>
    protected string MoreColumns { get; set; } = "";

    /// <summary>Empty on the MySQL family.</summary>
    protected abstract string SchemaJson { get; }
    protected abstract string RelatedSchemaJson { get; }
    protected abstract string Int { get; }
    /// <summary>A text type that tells upper from lower case, and one that does not.</summary>
    protected abstract string CaseSensitive { get; }
    protected abstract string CaseInsensitive { get; }
    protected abstract string DropTables { get; }
    /// <summary>A script that tries each insert and writes the label of each one that goes in to <see cref="Accepted"/>.</summary>
    protected abstract string TryEach(params (string Label, string Insert)[] rows);
    /// <summary>Every key, check and foreign key of the table with its columns and state, in one text.</summary>
    protected abstract string Rules();

    [SetUp]
    [TearDown]
    public void Clean()
    {
        MoreColumns = "";
        Exec(DropTables);
    }

    [Test]
    public void ARowThatBreaksAKey_IsRefused_WhileTheDeployStillRuns()
    {
        FirstDeploy();
        var before = Rules();
        WriteFile("Between", "rows.sql", TryEach(new[] {
            ("primary key", Insert(1, "'p'", "90")), ("unique index", Insert(11, "'a'", "91")), ("unique constraint", Insert(12, "'q'", "1")),
            ("check", Insert(13, "'r'", "93", qty: "-1")), ("column check", Insert(14, "'s'", "94", price: "-1")),
            ("foreign key", Insert(15, "'t'", "95", parent: "99")), ("foreign key to itself", Insert(16, "'u'", "96", self: "99")) }.Where(r => HasChecks || !r.Item1.Contains("check")).ToArray()));
        Declare("bigint");

        var deploy = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(deploy.DescribeAudit(), Does.Contain("rebuilt"), Log(deploy));
            Assert.That(WentIn(), Is.Empty, "the rows that went in");
            Assert.That(deploy.Failure, Is.Null, Log(deploy));
            Assert.That(Rules(), Is.EqualTo(before));
            Assert.That(Count($"SELECT COUNT(*) FROM {Table}"), Is.EqualTo(2));
            Assert.That(deploy.Audit.Where(r => r.ObjectType != "table" && r.ObjectType != "column"), Is.Empty, deploy.DescribeAudit());
        });
        Assert.That(Deploy(whatIf: true).Audit, Is.Empty, "the next preview");
    }

    [Test]
    public void AKeyThePackageChanges_IsTheNewOneAfterwards()
    {
        FirstDeploy();
        WriteFile("Between", "rows.sql", TryEach(("the old key", Insert(11, "'a'", "91"))));
        Declare("bigint", DeclaredIndexes.Replace("\"code\"", "\"code,qty\""));

        var preview = Deploy(whatIf: true);
        var deploy = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(WentIn(), Is.Empty);
            Assert.That(Rules(), Does.Contain("ux_rbk_code(code,qty)"));
            Assert.That(Actions(deploy, "ux_rbk_code"), Is.EqualTo(Actions(preview, "ux_rbk_code").Replace("wouldDrop", "dropped").Replace("wouldCreate", "created")).And.Not.Empty);
        });
    }

    [Test]
    public void AKeyThePackageRemoves_IsGoneAfterwards()
    {
        FirstDeploy();
        Declare("bigint", DeclaredIndexes[(DeclaredIndexes.IndexOf("}, {") + 3)..]);

        var preview = Deploy(whatIf: true);
        var deploy = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Rules(), Does.Not.Contain("ux_rbk_code").And.Contain("uq_rbk_tag"));
            Assert.That(Actions(preview, "ux_rbk_code"), Is.EqualTo("wouldDrop"), preview.DescribeAudit());
            Assert.That(Actions(deploy, "ux_rbk_code"), Is.EqualTo("dropped"), deploy.DescribeAudit());
        });
    }

    [Test]
    public void AKeyOnAColumnThatGoes_GoesWithIt()
    {
        FirstDeploy();
        Declare("bigint", """{ "Name": "ux_rbk_code", "Unique": true, "IndexColumns": "code" }""", withTag: false);

        Deploy();

        Assert.That(Rules(), Does.Not.Contain("uq_rbk_tag").And.Contain("ux_rbk_code(code)"));
    }

    // 'b' and 'B' are two values until the column stops telling case apart, and the key is made wider in the same package.
    [Test]
    public void AKeyTheChangedColumnWouldBreak_ButThePackageChangesToo_DoesNotStopTheDeploy()
    {
        FirstDeploy();
        Exec($"UPDATE {Table} SET code = 'A', qty = 2 WHERE id = 2");
        Declare("bigint", DeclaredIndexes.Replace("\"code\"", "\"code,qty\""), codeType: CaseInsensitive);

        var deploy = Deploy();

        Assert.That(Rules(), Does.Contain("ux_rbk_code(code,qty)"), Log(deploy));
    }

    [Test]
    public void AKeyTheChangedColumnBreaks_FailsTheDeploy_AndTheOldTableStaysWithItsKeys()
    {
        FirstDeploy();
        Exec($"UPDATE {Table} SET code = 'A' WHERE id = 2");
        var before = Rules();
        Declare("bigint", codeType: CaseInsensitive);

        var deploy = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(deploy.Failure, Is.Not.Null);
            Assert.That(Log(deploy), Does.Contain("ux_rbk_code"));
            Assert.That(Rules(), Is.EqualTo(before));
            Assert.That(Count($"SELECT COUNT(*) FROM {Table}"), Is.EqualTo(2));
            Assert.That(Count($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = '{Table}' AND COLUMN_NAME = 'amount' AND DATA_TYPE = 'bigint'{InThisDatabase}"), Is.Zero, "nothing was rebuilt");
        });
    }

    protected void FirstDeploy()
    {
        WritePackage(Folders, "Between");
        WriteFile("Tables", "parent.json", $$"""
            { {{SchemaJson}}"Name": "{{Parent}}", "Columns": [ { "Name": "id", "DataType": "{{Int}}", "Nullable": false } ],
              "Indexes": [ { "Name": "{{PrimaryKeyName(Parent)}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
            """);
        Declare(Int);
        Deploy();
        Exec($"INSERT INTO {Parent} (id) VALUES (1)");
        Exec(Insert(1, "'a'", "1"));
        Exec(Insert(2, "'b'", "2", self: "1"));
    }

    protected void Declare(string amountType, string indexes = null, string codeType = null, bool withTag = true) => WriteFile("Tables", "table.json", $$"""
        { {{SchemaJson}}"Name": "{{Table}}", "RebuildPolicy": { "Mode": "ALWAYS" },
          "Columns": [ { "Name": "id", "DataType": "{{Int}}", "Nullable": false }, {{codeType ?? CaseSensitive}},
                       {{(withTag ? $$"""{ "Name": "tag", "DataType": "{{Int}}", "Nullable": true },""" : "")}}
                       { "Name": "qty", "DataType": "{{Int}}", "Nullable": true }, { "Name": "price", "DataType": "{{Int}}", "Nullable": true{{PriceCheck}} },
                       {{MoreColumns}}
                       { "Name": "parent_id", "DataType": "{{Int}}", "Nullable": true }, { "Name": "self_id", "DataType": "{{Int}}", "Nullable": true },
                       { "Name": "amount", "DataType": "{{amountType}}", "Nullable": true } ],
          "Indexes": [ { "Name": "{{PrimaryKeyName(Table)}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" }, {{indexes ?? DeclaredIndexes}} ],
          "CheckConstraints": [ {{CheckConstraints}} ],
          "ForeignKeys": [ { "Name": "fk_rbk_parent", "Columns": "parent_id", {{RelatedSchemaJson}}"RelatedTable": "{{Parent}}", "RelatedColumns": "id" },
                           { "Name": "fk_rbk_self", "Columns": "self_id", {{RelatedSchemaJson}}"RelatedTable": "{{Table}}", "RelatedColumns": "id" } ] }
        """);

    protected virtual string PrimaryKeyName(string table) => $"pk_{table}";

    protected static string Insert(int id, string code, string tag, string qty = "1", string price = "1", string parent = "1", string self = "NULL") =>
        $"INSERT INTO {Table} (id, code, tag, qty, price, parent_id, self_id, amount) VALUES ({id}, {code}, {tag}, {qty}, {price}, {parent}, {self}, 5)";

    protected string WentIn() => string.Join(", ", Enumerable.Range(1, (int)Count($"SELECT COUNT(*) FROM {Accepted}")).Select(n => Scalar($"SELECT MIN(a.label) FROM {Accepted} a WHERE (SELECT COUNT(*) FROM {Accepted} b WHERE b.label <= a.label) = {n}")));

    private static string Actions(DeployResult run, string name) => string.Join(",", run.Audit.Where(r => r.ObjectName.Contains(name)).Select(r => r.Action));

    private static string Log(DeployResult run) => string.Join("\n", run.Log);
}
