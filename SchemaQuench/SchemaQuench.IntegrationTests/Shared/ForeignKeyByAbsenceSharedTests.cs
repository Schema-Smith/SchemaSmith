// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Linq;
using NUnit.Framework;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// DropForeignKeysRemovedFromProduct drops a foreign key on a table the package declares when the package does not
/// declare the key, whoever made it; a table the package does not declare is not its to change. MySQL and MariaDB
/// dropped only the keys a deploy had created, so a key added by hand stayed there and went everywhere else.
/// </summary>
[NonParallelizable]
public abstract class ForeignKeyByAbsenceSharedTests : ObjectScriptDeployFixture
{
    protected sealed override string ProductName => "ForeignKeyByAbsenceProduct";

    /// <summary>The identifier as the engine's packages write it; it also serves in plain SQL.</summary>
    protected abstract string Quote(string name);

    /// <summary>The primary key's name for a table: MySQL and MariaDB call every primary key PRIMARY.</summary>
    protected abstract string PrimaryKeyName(string table);

    private const string Parent = "fkba_parent", Child = "fkba_child", Unmanaged = "fkba_unmanaged";
    private const string HandOnChild = "fk_fkba_child_by_hand", HandOnUnmanaged = "fk_fkba_unmanaged_by_hand";

    [SetUp]
    [TearDown]
    public void DropTables()
    {
        Exec($"DROP TABLE IF EXISTS {Quote(Unmanaged)}");
        Exec($"DROP TABLE IF EXISTS {Quote(Child)}");
        Exec($"DROP TABLE IF EXISTS {Quote(Parent)}");
    }

    private string Table(string name, string extraColumn, string more = "") => $$"""
        { "Name": "{{Quote(name)}}",
          "Columns": [ { "Name": "{{Quote("id")}}", "DataType": "INT" }{{extraColumn}} ],
          "Indexes": [ { "Name": "{{PrimaryKeyName(name)}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "{{Quote("id")}}" } ]{{(more == "" ? "" : ", " + more)}} }
        """;

    private long Keys(string name) =>
        Count($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS WHERE CONSTRAINT_NAME = '{name}' AND CONSTRAINT_TYPE = 'FOREIGN KEY'");

    [Test]
    public void AKeyAddedByHandToADeclaredTable_IsDropped_AndOneOnATableThePackageDoesNotDeclareStays()
    {
        WritePackage("");
        WriteFile("Tables", $"{Parent}.json", Table(Parent, ""));
        WriteFile("Tables", $"{Child}.json", Table(Child, $$""", { "Name": "{{Quote("parent_id")}}", "DataType": "INT", "Nullable": true }"""));
        Deploy();
        Exec($"ALTER TABLE {Quote(Child)} ADD CONSTRAINT {Quote(HandOnChild)} FOREIGN KEY ({Quote("parent_id")}) REFERENCES {Quote(Parent)} ({Quote("id")})");
        Exec($"CREATE TABLE {Quote(Unmanaged)} ({Quote("id")} INT NOT NULL PRIMARY KEY, {Quote("parent_id")} INT NULL, "
             + $"CONSTRAINT {Quote(HandOnUnmanaged)} FOREIGN KEY ({Quote("parent_id")}) REFERENCES {Quote(Parent)} ({Quote("id")}))");
        Assert.That(Keys(HandOnChild), Is.EqualTo(1), "setup: the key added by hand");

        var run = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Keys(HandOnChild), Is.Zero, "the declared table's undeclared key is dropped: " + run.DescribeAudit());
            Assert.That(Keys(HandOnUnmanaged), Is.EqualTo(1), "a table the package does not declare keeps its key");
        });
    }

    private const string Declared = "fk_fkba_child_declared";

    private string KeyOnChild(string column = "parent_id", string related = Parent) => $$"""
        "ForeignKeys": [ { "Name": "{{Quote(Declared)}}", "Columns": "{{Quote(column)}}", "RelatedTable": "{{Quote(related)}}", "RelatedColumns": "{{Quote("id")}}" } ]
        """;

    private void WriteParentAndChild(string parentIds, string onChild)
    {
        WritePackage("");
        WriteFile("Tables", $"{Parent}.json", Table(Parent, "", "\"DataDelivery\": { \"ContentFile\": \"parent.tabledata\", \"MergeType\": \"Insert/Update/Delete\" }"));
        WriteFile("", "parent.tabledata", "[ " + string.Join(", ", parentIds.Split(',').Select(id => $"{{ \"id\": {id} }}")) + " ]");
        WriteFile("Tables", $"{Child}.json", Table(Child, $$""", { "Name": "{{Quote("parent_id")}}", "DataType": "INT", "Nullable": true }""", onChild));
    }

    private void DeployThreeParentsWithAChildOfTheThird()
    {
        if (Platform == Platform.MySQL && Count("SELECT CAST(SUBSTRING_INDEX(VERSION(), '.', 1) AS UNSIGNED)") < 8)
            Assert.Ignore("Data delivery requires MySQL 8.0 (JSON_TABLE); this target downgrades it.");
        WriteParentAndChild("1,2,3", KeyOnChild());
        Deploy(deliverData: true);
        Exec($"INSERT INTO {Quote(Child)} ({Quote("id")}, {Quote("parent_id")}) VALUES (1, 3)");
        Assert.That(Keys(Declared), Is.EqualTo(1), "setup: the declared key");
    }

    private string Rows() => $"{Count($"SELECT COUNT(*) FROM {Quote(Parent)}")} parents, {Count($"SELECT COUNT(*) FROM {Quote(Child)}")} children, {Keys(Declared)} keys";

    [Test]
    public void AKeyAndARowItReferences_LeaveThePackageInOneDeploy()
    {
        DeployThreeParentsWithAChildOfTheThird();
        WriteParentAndChild("1,2", "");

        var preview = Deploy(whatIf: true, deliverData: true);
        Assert.That(Rows(), Is.EqualTo("3 parents, 1 children, 1 keys"), "the preview changes nothing");
        var deploy = Deploy(deliverData: true);

        Assert.Multiple(() =>
        {
            Assert.That(preview.Audit.Count(r => r.Action == "wouldDrop" && r.ObjectName.Contains(Declared)), Is.EqualTo(1), "the preview names the key once: " + preview.DescribeAudit());
            Assert.That(Rows(), Is.EqualTo("2 parents, 1 children, 0 keys"), deploy.DescribeAudit());
            Assert.That(deploy.Audit.Count(r => r.Action == "dropped" && r.ObjectName.Contains(Declared)), Is.EqualTo(1), "the summary names the key once: " + deploy.DescribeAudit());
        });
    }

    [Test]
    public void ADeployThatFailsAfterTheKeyIsDropped_KeepsEveryRow_AndTheNextOneFinishes()
    {
        DeployThreeParentsWithAChildOfTheThird();
        WriteParentAndChild("1,2,null", "");

        Deploy(deliverData: true, expectSuccess: false);
        var afterTheFailure = Rows();
        WriteParentAndChild("1,2", "");
        Deploy(deliverData: true);

        Assert.Multiple(() =>
        {
            Assert.That(afterTheFailure, Is.EqualTo("3 parents, 1 children, 0 keys"));
            Assert.That(Rows(), Is.EqualTo("2 parents, 1 children, 0 keys"));
        });
    }

    [Test]
    public void AKeyTheSettingsKeep_StillGuardsItsRows([Values] bool byTheRun)
    {
        DeployThreeParentsWithAChildOfTheThird();
        WriteParentAndChild("1,2", byTheRun ? "" : "\"DropForeignKeysRemovedFromProduct\": false");

        Deploy(deliverData: true, expectSuccess: false, preventDrop: byTheRun);

        Assert.That(Rows(), Is.EqualTo("3 parents, 1 children, 1 keys"));
    }
}
