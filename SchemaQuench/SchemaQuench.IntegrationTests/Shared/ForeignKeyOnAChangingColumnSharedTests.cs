// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

// MySQL and MariaDB refuse to change a column a foreign key uses, so the deploy drops the key, changes the column and puts
// the key back afterwards. Rows that no longer match under the new definitions stop the deploy before the key is dropped.
public abstract class ForeignKeyOnAChangingColumnSharedTests : ObjectScriptDeployFixture
{
    protected const string Parent = "fcc_parent", Child = "fcc_child", TextKey = "fk_fcc_child_k", NumberKey = "fk_fcc_child_d";
    private const string CaseInsensitive = "utf8mb4_general_ci", Binary = "utf8mb4_bin";

    private string Qualified(string name) => $"`{MainDb}`.`{name}`";

    [SetUp]
    [TearDown]
    public void DropTables() => TransientRetry.Run(() =>
    {
        Exec($"DROP TABLE IF EXISTS {Qualified(Child)}");
        Exec($"DROP TABLE IF EXISTS {Qualified(Parent)}");
    });

    private void WriteTables(string collation = CaseInsensitive, string number = "DECIMAL(6,2)", string text = "VARCHAR(10)", bool childTextNullable = true, string childCollation = null, string amount = null)
    {
        WriteFile("Tables", Parent + ".json", $$"""
            { "Name": "{{Parent}}",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false },
                           { "Name": "k", "DataType": "{{text}}", "Collation": "{{collation}}", "Nullable": false },
                           { "Name": "d", "DataType": "{{number}}", "Nullable": false }{{(amount == null ? "" : $$""", { "Name": "e", "DataType": "{{amount}}", "Nullable": true }, { "Name": "g", "DataType": "DECIMAL(8,2)", "Nullable": true, "Generated": "STORED", "GenerationExpression": "`e` * 2" }""")}} ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" },
                           { "Name": "uq_fcc_parent_k", "Unique": true, "IndexColumns": "k" },
                           { "Name": "uq_fcc_parent_d", "Unique": true, "IndexColumns": "d" }{{(amount == null ? "" : """, { "Name": "uq_fcc_parent_g", "Unique": true, "IndexColumns": "g" }""")}} ] }
            """);
        WriteFile("Tables", Child + ".json", $$"""
            { "Name": "{{Child}}",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false },
                           { "Name": "k", "DataType": "{{text}}", "Collation": "{{childCollation ?? collation}}", "Nullable": {{(childTextNullable ? "true" : "false")}} },
                           { "Name": "d", "DataType": "{{number}}", "Nullable": true } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "ForeignKeys": [ { "Name": "{{TextKey}}", "Columns": "k", "RelatedTable": "{{Parent}}", "RelatedColumns": "k" },
                               { "Name": "{{NumberKey}}", "Columns": "d", "RelatedTable": "{{Parent}}", "RelatedColumns": "d" } ] }
            """);
    }

    private void Deployed(string childKey)
    {
        WritePackage("");
        WriteTables();
        Deploy();
        Exec($"INSERT INTO {Qualified(Parent)} (id, k, d) VALUES (1, 'A', 1.24), (2, 'B', 2.50)");
        Exec($"INSERT INTO {Qualified(Child)} (id, k, d) VALUES (1, {childKey}, 1.24), (2, NULL, NULL)");
    }

    private string Collation(string table) => Scalar(
        $"SELECT COLLATION_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{table}' AND COLUMN_NAME = 'k'")?.ToString();

    private string NumberType(string table) => Scalar(
        $"SELECT COLUMN_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{table}' AND COLUMN_NAME = 'd'")?.ToString();

    private string TextType(string table) => Scalar(
        $"SELECT COLUMN_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{table}' AND COLUMN_NAME = 'k'")?.ToString();

    private long ForeignKeyCount(string key) => Count(
        $"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Child}' AND CONSTRAINT_NAME = '{key}' AND CONSTRAINT_TYPE = 'FOREIGN KEY'");

    private static string Log(DeployResult run) => string.Join(" | ", run.Log);

    [Test]
    public void ACollationChangeTheRowsNoLongerMatch_IsRefused_AndTheKeyAndColumnsStay()
    {
        Deployed("'a'");
        WriteTables(collation: Binary);

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, "'a' matches 'A' only case-insensitively: " + Log(run));
            Assert.That(run.Log, Has.Some.Contains($"{TextKey}` as declared: 1 row(s)"), Log(run));
            Assert.That(ForeignKeyCount(TextKey), Is.EqualTo(1), "the key stays");
            Assert.That(ForeignKeyCount(NumberKey), Is.EqualTo(1), "the other key on the table stays too");
            Assert.That(Collation(Parent), Is.EqualTo(CaseInsensitive));
            Assert.That(Collation(Child), Is.EqualTo(CaseInsensitive));
        });
    }

    [Test]
    public void ACollationChangeTheRowsStillMatch_IsMade_AndTheKeyIsBack()
    {
        Deployed("'A'");
        WriteTables(collation: Binary);

        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(Collation(Parent), Is.EqualTo(Binary));
            Assert.That(Collation(Child), Is.EqualTo(Binary));
            Assert.That(ForeignKeyCount(TextKey), Is.EqualTo(1));
            Assert.That(ForeignKeyCount(NumberKey), Is.EqualTo(1));
        });
    }

    // Both sides of a DECIMAL key change together, so the rows keep matching; but 1.24 and 1.21 both round to 1.2, which
    // the parent's unique key refuses, and the column change fails after the key came off.
    [TestCase(false)]
    [TestCase(true)]
    public void ANumberTypeChange_ThatTheParentsUniqueKeyRefuses_KeepsTheForeignKey(bool fits)
    {
        Deployed("'A'");
        if (!fits) Exec($"INSERT INTO {Qualified(Parent)} (id, k, d) VALUES (3, 'C', 1.21)");
        WriteTables(number: "DECIMAL(6,1)");

        Assert.That(Deploy(whatIf: true).WouldFail(), fits ? Is.Empty : Does.Contain("index fcc_parent.uq_fcc_parent_d: 2 row(s) would share a value"));
        var run = Deploy(expectSuccess: fits);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure is null, Is.EqualTo(fits), Log(run));
            Assert.That(ForeignKeyCount(NumberKey), Is.EqualTo(1), "the key on d is in place");
            Assert.That(ForeignKeyCount(TextKey), Is.EqualTo(1), "the key on k is in place");
            Assert.That(NumberType(Parent), Is.EqualTo(fits ? "decimal(6,1)" : "decimal(6,2)"));
            if (!fits)
                Assert.That(run.Log, Has.Some.Contains("uq_fcc_parent_d` as declared: 2 row(s)"), Log(run));
        });
    }

    // The unique key is on a generated column that reads the changing one: 3.24 and 3.21 round to one number, doubled too.
    [TestCase(false)]
    [TestCase(true)]
    public void ANumberTypeChange_ThatAUniqueKeyOnAGeneratedColumnRefuses_KeepsTheForeignKey(bool fits)
    {
        WritePackage("");
        WriteTables(amount: "DECIMAL(6,2)");
        Deploy();
        Exec($"INSERT INTO {Qualified(Parent)} (id, k, d, e) VALUES (1, 'A', 1.24, 3.24), (2, 'B', 2.50, {(fits ? "4.50" : "3.21")})");
        Exec($"INSERT INTO {Qualified(Child)} (id, k, d) VALUES (1, 'A', 1.24)");
        WriteTables(number: "DECIMAL(6,1)", amount: "DECIMAL(6,1)");

        var run = Deploy(expectSuccess: fits);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure is null, Is.EqualTo(fits), Log(run));
            Assert.That(ForeignKeyCount(NumberKey), Is.EqualTo(1), "the key on d is in place: " + Log(run));
            if (!fits)
                Assert.That(run.Log, Has.Some.Contains("uq_fcc_parent_g` as declared: 2 row(s)"), Log(run));
            Assert.That(NumberType(Parent), Is.EqualTo(fits ? "decimal(6,1)" : "decimal(6,2)"));
        });
    }

    [Test]
    public void ThePreview_WarnsOfTheRefusal_AndChangesNothing()
    {
        Deployed("'a'");
        WriteTables(collation: Binary);

        var run = Deploy(whatIf: true);

        Assert.Multiple(() =>
        {
            Assert.That(run.Log, Has.Some.Contains($"Would refuse foreign key `{Child}`.`{TextKey}` as declared: 1 row(s)"), Log(run));
            Assert.That(run.WouldFail(), Does.Contain($"foreignKey {Child}.{TextKey}: 1 row(s) would have no matching row"));
            Assert.That(ForeignKeyCount(TextKey), Is.EqualTo(1));
            Assert.That(Collation(Child), Is.EqualTo(CaseInsensitive));
        });
    }

    // Other changes a strict sql_mode refuses for the rows stored, each of which once failed after the keys came off.
    [TestCase("notnull", "column `fcc_child`.`k` as declared: 1 row(s) hold NULL")]
    [TestCase("toolong", "column `fcc_child`.`k` as declared: a stored value does not fit VARCHAR(5)")]
    [TestCase("range", "column `fcc_child`.`d` as declared: a stored value does not fit DECIMAL(3,1)")]
    public void AColumnChangeTheRowsRefuse_IsRefusedBeforeAnyKeyComesOff(string kind, string reason)
    {
        Deployed("'A'");
        if (kind == "toolong")
        {
            Exec($"INSERT INTO {Qualified(Parent)} (id, k, d) VALUES (3, 'ABCDEFG', 3.00)");
            Exec($"INSERT INTO {Qualified(Child)} (id, k, d) VALUES (3, 'ABCDEFG', 3.00)");
        }
        if (kind == "range")
        {
            Exec($"INSERT INTO {Qualified(Parent)} (id, k, d) VALUES (3, 'C', 1234.56)");
            Exec($"INSERT INTO {Qualified(Child)} (id, k, d) VALUES (3, 'C', 1234.56)");
        }
        switch (kind)
        {
            case "notnull": WriteTables(collation: Binary, childTextNullable: false); break;
            case "toolong": WriteTables(text: "VARCHAR(5)"); break;
            default: WriteTables(number: "DECIMAL(3,1)"); break;
        }

        var preview = Deploy(whatIf: true);
        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Failure, Is.Not.Null, Log(run));
            Assert.That(run.Log, Has.Some.Contains(reason), Log(run));
            Assert.That(preview.WouldFail(), Does.Contain(reason.Replace("`", "").Replace(" as declared", "")), "the preview's summary says so");
            Assert.That(ForeignKeyCount(TextKey), Is.EqualTo(1), "the key on k stays");
            Assert.That(ForeignKeyCount(NumberKey), Is.EqualTo(1), "the key on d stays");
            Assert.That(Collation(Child), Is.EqualTo(CaseInsensitive), "nothing was changed");
            Assert.That(TextType(Child), Is.EqualTo("varchar(10)"));
            Assert.That(NumberType(Child), Is.EqualTo("decimal(6,2)"));
        });
    }

    // A narrower DECIMAL that only rounds the stored values is made: the engine warns and goes on.
    [Test]
    public void ANumberNarrowingThatOnlyRounds_IsMade_AndBothKeysAreBack()
    {
        Deployed("'A'");
        WriteTables(number: "DECIMAL(5,1)");

        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(NumberType(Child), Is.EqualTo("decimal(5,1)"));
            Assert.That(NumberType(Parent), Is.EqualTo("decimal(5,1)"));
            Assert.That(ForeignKeyCount(TextKey), Is.EqualTo(1));
            Assert.That(ForeignKeyCount(NumberKey), Is.EqualTo(1));
        });
    }

    // Only the referencing side's collation changes: the engine refuses the key whatever the rows (3780).
    [Test]
    public void ACollationChangeOnOneSideOnly_IsRefused_AndTheKeyStays()
    {
        Deployed("'A'");
        WriteTables(childCollation: Binary);

        var preview = Deploy(expectSuccess: false, whatIf: true);
        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(preview.Failure?.Error, Does.Contain($"foreignKey {Child}.{TextKey}: ").And.Contain("must match"), "no row decides it, so the preview fails too: " + Log(preview));
            Assert.That(run.Failure, Is.Not.Null, Log(run));
            Assert.That(run.Log, Has.Some.Contains($"`{Child}`.`k` would be {Binary} and `{Parent}`.`k` {CaseInsensitive}"), Log(run));
            Assert.That(ForeignKeyCount(TextKey), Is.EqualTo(1), "the key stays");
            Assert.That(Collation(Child), Is.EqualTo(CaseInsensitive), "nothing was changed");
        });
    }

    private void DeployedWithAScriptBeforeTheKeysStep(string script)
    {
        WritePackage("""{ "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""", "Between");
        WriteTables();
        Deploy();
        Exec($"INSERT INTO {Qualified(Parent)} (id, k, d) VALUES (1, 'A', 1.24), (2, 'B', 2.50)");
        Exec($"INSERT INTO {Qualified(Child)} (id, k, d) VALUES (1, 'A', 1.24)");
        WriteTables(collation: Binary);
        WriteFile("Between", "010_before_keys.sql", script + "\nSELECT * FROM fcc_no_such_table;");
    }

    private bool RefusesAChildWithNoParent()
    {
        try
        {
            Exec($"INSERT INTO {Qualified(Child)} (id, k) VALUES (90, 'Z')");
            return false;
        }
        catch (System.Data.Common.DbException)
        {
            return true;
        }
    }

    private long Recorded() => Count($"SELECT COUNT(*) FROM `{MainDb}`.SchemaSmith_RebuildSetAsideForeignKeys WHERE ChildTable = '{Child}'");

    // The column change is made, and the step that adds the keys is not reached.
    [Test]
    public void ADeployThatFailsAfterTheKeyCameOff_PutsItBack()
    {
        DeployedWithAScriptBeforeTheKeysStep("");

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var run = Deploy(expectSuccess: false);

            Assert.Multiple(() =>
            {
                Assert.That(run.Failure, Is.Not.Null, "the script fails");
                Assert.That(Collation(Child), Is.EqualTo(Binary), "setup: the column was changed");
                Assert.That(ForeignKeyCount(TextKey), Is.EqualTo(1), $"the key is back after attempt {attempt}: " + Log(run));
                Assert.That(RefusesAChildWithNoParent(), Is.True, "in force");
                Assert.That(Recorded(), Is.Zero, "nothing stays recorded");
            });
        }

        WriteFile("Between", "010_before_keys.sql", "SELECT 1;");
        Deploy();
        Assert.That(ForeignKeyCount(TextKey), Is.EqualTo(1));
    }

    [Test]
    public void AKeyPutBackOverRowsThatBreakIt_IsNamedInAWarning()
    {
        DeployedWithAScriptBeforeTheKeysStep($"INSERT INTO {Qualified(Child)} (id, k) VALUES (5, 'Q');");

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(Count($"SELECT COUNT(*) FROM {Qualified(Child)} WHERE k = 'Q'"), Is.EqualTo(1), "setup: the row was written while the key was off");
            Assert.That(ForeignKeyCount(TextKey), Is.EqualTo(1), Log(run));
            Assert.That(RefusesAChildWithNoParent(), Is.True, "in force for the next row");
            Assert.That(run.Log, Has.Some.Match($"^WARN .*{Child}.*{TextKey}.*rows.*no matching row"), Log(run));
        });
    }

    [Test]
    public void AKeyThatCannotGoBack_IsNamed_AndTheNextDeployThatSucceedsAddsIt()
    {
        DeployedWithAScriptBeforeTheKeysStep($"ALTER TABLE {Qualified(Parent)} DROP INDEX uq_fcc_parent_k;");

        var run = Deploy(expectSuccess: false);

        Assert.Multiple(() =>
        {
            Assert.That(ForeignKeyCount(TextKey), Is.Zero, "setup: its parent has no index for it");
            Assert.That(run.Log, Has.Some.Contains(TextKey).And.Some.Contains("has no index for it to reference"), Log(run));
            Assert.That(Recorded(), Is.EqualTo(1), "it stays recorded");
        });

        WriteFile("Between", "010_before_keys.sql", "SELECT 1;");
        Deploy();
        Assert.Multiple(() =>
        {
            Assert.That(ForeignKeyCount(TextKey), Is.EqualTo(1));
            Assert.That(Recorded(), Is.Zero, "nothing stays recorded");
        });
    }
}
