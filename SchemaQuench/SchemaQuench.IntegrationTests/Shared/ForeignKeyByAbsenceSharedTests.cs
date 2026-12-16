// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;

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

    private string Table(string name, string extraColumn) => $$"""
        { "Name": "{{Quote(name)}}",
          "Columns": [ { "Name": "{{Quote("id")}}", "DataType": "INT" }{{extraColumn}} ],
          "Indexes": [ { "Name": "{{PrimaryKeyName(name)}}", "PrimaryKey": true, "Unique": true, "IndexColumns": "{{Quote("id")}}" } ] }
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
}
