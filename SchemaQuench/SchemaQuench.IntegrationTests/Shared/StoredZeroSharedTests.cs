// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A server gives a stored 0 the next number when its column becomes AUTO_INCREMENT. The deploy keeps it, so a row of
/// another table that references the 0 still names the same row.
/// </summary>
public abstract class StoredZeroSharedTests : ObjectScriptDeployFixture
{
    protected sealed override string ProductName => "StoredZeroProduct";
    private const string P = "sz_p", C = "sz_c";

    /// <summary>Where a 0 is kept, MariaDB turns a NULL into 0 and does not number it.</summary>
    protected abstract bool NumbersRowsBesideAKeptZero { get; }

    [SetUp]
    [TearDown]
    public void Clean() => Exec($"DROP TABLE IF EXISTS {C}, {P}");

    [TestCase("Off")]
    [TestCase("Prefer")]
    public void AStoredZero_StaysZero_WhenItsColumnBecomesAutoIncrement(string onlineApply)
    {
        Declare(autoIncrement: false, onlineApply);
        Deploy();
        Exec($"INSERT INTO {P} (id, w) VALUES (0, 'zero'), (1, 'one'), (7, 'seven')");
        Declare(autoIncrement: true, onlineApply);

        Deploy(whatIf: true);
        Deploy();

        Assert.That(Rows(), Is.EqualTo("0=zero,1=one,7=seven"));
        Exec($"INSERT INTO {P} (w) VALUES ('next')");
        Assert.That(Deploy().Audit, Has.None.Matches<ChangeAuditRow>(r => r.ObjectName.Contains(P)), "the second deploy finds nothing to do");
        Assert.That(Rows(), Is.EqualTo("0=zero,1=one,7=seven,8=next"));
    }

    // MySQL and the oldest MariaDB servers refuse the change while a foreign key references the column.
    [Test]
    public void AStoredZeroThatAnotherTableReferences_StaysZero()
    {
        Declare(autoIncrement: false, child: true);
        Deploy();
        Exec($"INSERT INTO {P} (id, w) VALUES (0, 'zero'), (3, 'three')");
        Exec($"INSERT INTO {C} (id, pid) VALUES (1, 0), (2, 3)");
        Declare(autoIncrement: true, child: true);

        var deploy = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(IsAutoIncrement(), Is.EqualTo(deploy.Failure == null), "changed, or refused");
            Assert.That(Rows(), Is.EqualTo("0=zero,3=three"));
            Assert.That(Count($"SELECT COUNT(*) FROM {C} WHERE pid NOT IN (SELECT id FROM {P})"), Is.Zero, "rows without a parent");
        });
    }

    // With the mode that keeps a 0, MariaDB stores a NULL as 0 and refuses the second one.
    [Test]
    public void RowsWithoutAValue_StillGetTheNextNumbers()
    {
        Declare(autoIncrement: false, nullable: true);
        Deploy();
        Exec($"INSERT INTO {P} (id, w) VALUES (3, 'three'), (NULL, 'a'), (NULL, 'b')");
        Declare(autoIncrement: true);

        Deploy();

        Assert.That(Count($"SELECT COUNT(*) FROM {P} WHERE id > 0"), Is.EqualTo(3));
    }

    [Test]
    public void AStoredZeroBesideRowsWithoutAValue_IsNeverRenumbered()
    {
        Declare(autoIncrement: false, nullable: true);
        Deploy();
        Exec($"INSERT INTO {P} (id, w) VALUES (0, 'zero'), (3, 'three'), (NULL, 'a')");
        Declare(autoIncrement: true);

        var deploy = Deploy(expectSuccess: NumbersRowsBesideAKeptZero);

        Assert.That(Scalar($"SELECT w FROM {P} WHERE id = 0"), Is.EqualTo("zero"));
        if (NumbersRowsBesideAKeptZero)
        {
            Assert.That(Count($"SELECT COUNT(*) FROM {P} WHERE id > 0"), Is.EqualTo(2));
            return;
        }
        Assert.Multiple(() =>
        {
            Assert.That(string.Join("\n", deploy.Log), Does.Contain($"`{P}`.`id` becomes AUTO_INCREMENT and holds both 0 and NULL").And.Contain("Before script"));
            Assert.That(Count($"SELECT COUNT(*) FROM {P} WHERE id IS NULL"), Is.EqualTo(1), "the column stays as it was");
        });
    }

    private bool IsAutoIncrement() => Count($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{P}' AND COLUMN_NAME = 'id' AND EXTRA LIKE '%auto_increment%'") == 1;

    private string Rows() => Scalar($"SELECT GROUP_CONCAT(CONCAT(id, '=', w) ORDER BY id) FROM {P}")!.ToString()!;

    private void Declare(bool autoIncrement, string onlineApply = "Off", bool child = false, bool nullable = false)
    {
        WritePackage("");
        WriteFile("Tables", P + ".json", $$"""
            { "Name": "{{P}}", "OnlineApply": "{{onlineApply}}",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": {{(nullable ? "true" : "false")}}, "AutoIncrement": {{(autoIncrement ? "true" : "false")}} },
                           { "Name": "w", "DataType": "VARCHAR(10)", "Nullable": true } ],
              "Indexes": [ { "Name": "ux_sz_id", "Unique": true, "IndexColumns": "id" } ] }
            """);
        if (child)
            WriteFile("Tables", C + ".json", $$"""
                { "Name": "{{C}}", "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "pid", "DataType": "INT", "Nullable": true } ],
                  "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
                  "ForeignKeys": [ { "Name": "fk_sz", "Columns": "pid", "RelatedTable": "{{P}}", "RelatedColumns": "id" } ] }
                """);
    }
}
