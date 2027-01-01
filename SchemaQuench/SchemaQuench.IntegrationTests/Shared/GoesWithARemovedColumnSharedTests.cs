// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// What goes with a column the package removes, on SQL Server, MySQL and MariaDB. Another table's foreign key that the package
/// does not declare is lost for good, so it gets a warning; a hand-made check on the column is listed once, in the preview and
/// in the deploy. PostgreSQL's tests are in RemovedColumnReadersTests.
/// </summary>
[NonParallelizable]
public abstract class GoesWithARemovedColumnSharedTests : ObjectScriptDeployFixture
{
    private const string Part = "gwc_part", Other = "gwc_other";
    private const string Lost = Other + ".fk_gwc goes with column " + Part + ".code, which the package removes. The package does not declare the key, so nothing puts it back";

    protected virtual bool HasChecks => true;
    protected abstract string Drop(string table);

    [SetUp]
    [TearDown]
    public void DropThem()
    {
        Exec(Drop(Other));
        Exec(Drop(Part));
    }

    private bool OnSqlServer => Platform == Platform.SqlServer;

    private void Table(string name, string columns, string indexes = "", string keys = "")
    {
        var key = OnSqlServer ? $"PK_{name}" : "PRIMARY";
        WriteFile("Tables", (OnSqlServer ? "dbo." : "") + name + ".json", $$"""
            { {{(OnSqlServer ? "\"Schema\": \"dbo\", " : "")}}"Name": "{{name}}",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }{{columns}} ],
              "Indexes": [ { "Name": "{{key}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" }{{indexes}} ],
              "ForeignKeys": [ {{keys}} ] }
            """);
    }

    private static string Column(string name) => $$""", { "Name": "{{name}}", "DataType": "INT", "Nullable": true }""";

    private void PartTable(bool withCode) =>
        Table(Part, (withCode ? Column("code") : "") + Column("n"), withCode ? """, { "Name": "ux_gwc", "Unique": true, "UniqueConstraint": true, "IndexColumns": "code" }""" : "");

    private void OtherTable(bool withKey) =>
        Table(Other, Column("part_code"), "", withKey ? $$"""{ "Name": "fk_gwc", "Columns": "part_code", {{(OnSqlServer ? "\"RelatedTableSchema\": \"dbo\", " : "")}}"RelatedTable": "{{Part}}", "RelatedColumns": "code" }""" : "");

    private static string Plain(string text) => text?.Replace("[", "").Replace("]", "").Replace("`", "").Replace("dbo.", "") ?? "";

    private static string[] Lines(DeployResult run) => run.Log.Select(Plain).Where(l => l.Contains("goes with column")).ToArray();

    private static string[] Rows(DeployResult run, string type) =>
        run.Audit.Where(r => r.ObjectType == type).Select(r => $"{Plain(r.ObjectName)} {r.Action}").ToArray();

    [Test]
    public void AnotherTablesHandMadeKey_IsWarnedAbout()
    {
        WritePackage("");
        PartTable(true);
        Deploy();
        Exec($"CREATE TABLE {Other} (id INT NOT NULL PRIMARY KEY, part_code INT NULL, CONSTRAINT fk_gwc FOREIGN KEY (part_code) REFERENCES {Part} (code))");
        PartTable(false);

        var preview = Deploy(whatIf: true);
        var deployed = Deploy();

        Assert.Multiple(() =>
        {
            foreach (var run in new[] { preview, deployed })
            {
                Assert.That(Lines(run), Has.Length.EqualTo(1), string.Join("\n", run.Log));
                Assert.That(Lines(run), Has.All.StartsWith("WARN ").And.All.Contains(Lost));
            }
            Assert.That(Rows(preview, "foreignKey"), Is.EqualTo(new[] { $"{Other}.fk_gwc wouldDrop" }));
            Assert.That(Rows(deployed, "foreignKey"), Is.EqualTo(new[] { $"{Other}.fk_gwc dropped" }));
        });
    }

    // The package takes the key away itself: the key alone, with its table, or a key of the column's own table.
    [TestCase("key")]
    [TestCase("table")]
    [TestCase("own")]
    public void AKeyThePackageRemovesToo_GetsNoWarning(string removed)
    {
        WritePackage("");
        PartTable(true);
        if (removed != "own") OtherTable(true);
        Deploy();
        if (removed == "own") Exec($"ALTER TABLE {Part} ADD CONSTRAINT fk_gwc FOREIGN KEY (n) REFERENCES {Part} (code)");
        PartTable(false);
        if (removed == "key") OtherTable(false);
        if (removed == "table") System.IO.File.Delete(System.IO.Path.Join(TemplateDir, "Tables", (OnSqlServer ? "dbo." : "") + Other + ".json"));

        var preview = Deploy(whatIf: true, dropRemovedTables: true);
        var deployed = Deploy(dropRemovedTables: true);

        Assert.Multiple(() =>
        {
            Assert.That(Lines(preview), Is.Empty);
            Assert.That(Lines(deployed), Is.Empty);
            // SQL Server drops the table first, and its key with it.
            var listed = OnSqlServer && removed == "table" ? 0 : 1;
            Assert.That(Rows(preview, "foreignKey"), Has.Length.EqualTo(listed));
            Assert.That(Rows(deployed, "foreignKey"), Has.Length.EqualTo(listed));
        });
    }

    [Test]
    public void AHandMadeCheck_IsListedOnce_InThePreviewAndInTheDeploy([Values] bool keepChecks, [Values("code > 0", "code > 0 OR n > 0")] string check)
    {
        if (!HasChecks) Assert.Ignore("The server has no check constraints, or cannot say what they are.");
        WritePackage("");
        PartTable(true);
        Deploy();
        Exec($"ALTER TABLE {Part} ADD CONSTRAINT ck_gwc CHECK ({check})");
        PartTable(false);

        var preview = Deploy(whatIf: true, keepChecks: keepChecks);
        var deployed = Deploy(keepChecks: keepChecks);

        Assert.Multiple(() =>
        {
            Assert.That(Rows(preview, "constraint").Where(r => r.Contains("ck_gwc")), Is.EqualTo(new[] { $"{Part}.ck_gwc wouldDrop" }));
            Assert.That(Rows(deployed, "constraint").Where(r => r.Contains("ck_gwc")), Is.EqualTo(new[] { $"{Part}.ck_gwc dropped" }));
            Assert.That(Count("SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS WHERE CONSTRAINT_NAME = 'ck_gwc'"), Is.Zero);
        });
    }
}
