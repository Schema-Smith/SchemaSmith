// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.MySQL;

/// <summary>
/// H3 on MySQL and MariaDB: a type change that rounds or cuts values without an error, and a column whose generated status
/// changes, which the deploy drops and adds again. The demo servers run a strict sql_mode, so a narrowing that does not fit
/// refuses on its own; the non-strict answers are pinned on the classifier.
/// </summary>
public abstract class DestructiveChangeMySqlFamilyTests : DestructiveChangeSharedTests
{
    private const string Typed = "dc_typed";

    // MySQL before 8.0.16 has none, and MariaDB before 10.2.22 cannot list the ones it has.
    protected override bool HasChecks => System.Convert.ToInt64(Scalar("SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = 'information_schema' AND TABLE_NAME = 'CHECK_CONSTRAINTS'")) == 1;

    private void DeployTyped(string type, string value)
    {
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.{Typed}");
        WritePackage("");
        WriteFile("Tables", $"{Typed}.json", TypedJson(type));
        Deploy();
        Exec($"INSERT INTO `{MainDb}`.{Typed} (v) VALUES ({value})");
    }

    private static string TypedJson(string type, string extra = "", string table = "", bool nullable = true) => $$"""
        { "Name": "{{Typed}}"{{table}},
          "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false, "AutoIncrement": true },
                       { "Name": "w", "DataType": "INT", "Nullable": true },
                       { "Name": "v", "DataType": "{{type}}", "Nullable": {{(nullable ? "true" : "false")}}{{extra}} } ],
          "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
        """;

    // Accepting one table, or its column, used to accept its twin's, #925. A column is found in any case, a table only as spelled.
    [Test]
    public void UnderFail_AcceptingATableOrItsColumn_DoesNotAcceptTheTableApartOnlyInCase()
    {
        if (Count("SELECT @@lower_case_table_names") != 0) Assert.Ignore("Two tables apart only in case need lower_case_table_names 0.");
        const string twin = "Dc_Kept";
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.{twin}");
        try
        {
            WritePackage("");
            foreach (var table in new[] { Kept, Gone, twin }) WriteFile("Tables", $"{(table == twin ? "twin" : table)}.json", TableJson(table, "a", "b"));
            Deploy();

            WritePackage("");
            foreach (var table in new[] { Kept, twin }) WriteFile("Tables", $"{(table == twin ? "twin" : table)}.json", TableJson(table, "a"));
            WriteFile("Tables", TableFileName(Gone), TableJson(Gone, "a", "b"));
            var column = Deploy(expectSuccess: false, settings: Policy("fail", $"{Qualified(Gone)}; {Qualified(twin)}.B"));
            Assert.Multiple(() =>
            {
                Assert.That(column.Audit.Where(r => r.Action == "destructive").Select(r => $"{r.ObjectName} {r.Mode}"),
                    Is.EquivalentTo(new[] { $"{Qualified(twin)}.b notApplied", $"{Qualified(Kept)}.b refused" }));
                Assert.That(SumOf(Kept, "b"), Is.EqualTo(7), "the column that was not named keeps its values");
            });

            WritePackage("");
            WriteFile("Tables", TableFileName(Gone), TableJson(Gone, "a", "b"));
            var table1 = Deploy(expectSuccess: false, dropRemovedTables: true, settings: Policy("fail", Qualified(twin)));
            Assert.Multiple(() =>
            {
                Assert.That(table1.Audit.Where(r => r.Action == "destructive").Select(r => $"{r.ObjectName} {r.Mode}"),
                    Is.EquivalentTo(new[] { $"{Qualified(twin)} notApplied", $"{Qualified(Kept)} refused" }));
                Assert.That(RowCount(Kept), Is.EqualTo(1), "the table that was not named keeps its row");
            });

            Deploy(dropRemovedTables: true, settings: Policy("fail", $"{Qualified(twin)}; {Qualified(Kept)}"));
            Assert.That(Count($"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME IN ('{Kept}', '{twin}')"), Is.Zero, "both named, both dropped");
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS `{MainDb}`.{twin}");
        }
    }

    // A partitioned table removed from the package is refused by name further on; the gate must still judge every other
    // change in the step, or a column drop on another table goes ahead before that refusal.
    [Test]
    public void UnderFail_APartitionedTableRemoved_DoesNotLetAColumnDropThrough()
    {
        Exec($"ALTER TABLE `{MainDb}`.{Gone} PARTITION BY RANGE (id) (PARTITION p0 VALUES LESS THAN (1000000), PARTITION p1 VALUES LESS THAN MAXVALUE)");
        StopDeclaringColumnBAndTableGone();
        var result = Deploy(expectSuccess: false, dropRemovedTables: true, settings: Policy("fail"));

        Assert.Multiple(() =>
        {
            Assert.That(result.Failure?.Error, Does.Contain($"{MainDb}.{Kept}.b"), result.Failure?.Error);
            Assert.That(ColumnExists(Kept, "b"), Is.True, "the column is still there");
            Assert.That(SumOf(Kept, "b"), Is.EqualTo(7), "with its values");
            Assert.That(RowCount(Gone), Is.EqualTo(1), "the partitioned table is still there");
        });
    }

    private string Elsewhere => MainDb + "_dcx";

    private const string ReferencesTable = "id INT PRIMARY KEY, x INT, CONSTRAINT dc_fk FOREIGN KEY (x) REFERENCES ";

    // Every foreign key of that name, and the table it references.
    private string KeysNamedDcFk() => Scalar("SELECT GROUP_CONCAT(CONCAT(TABLE_SCHEMA, '.', TABLE_NAME, ' to ', REFERENCED_TABLE_NAME) ORDER BY TABLE_SCHEMA) "
        + $"FROM information_schema.KEY_COLUMN_USAGE WHERE CONSTRAINT_NAME = 'dc_fk' AND TABLE_SCHEMA IN ('{MainDb}', '{Elsewhere}')")?.ToString() ?? "";

    private void ReferenceFromAnotherDatabase(string table, string column)
    {
        if (table == Kept) Exec($"CREATE UNIQUE INDEX dc_ux ON `{MainDb}`.{Kept} ({column})");
        Exec($"CREATE DATABASE `{Elsewhere}`");
        Exec($"CREATE TABLE `{Elsewhere}`.dc_child ({ReferencesTable}`{MainDb}`.{table} ({column})) ENGINE=InnoDB");
    }

    [TearDown]
    public void DropTheOtherDatabase()
    {
        Exec($"DROP DATABASE IF EXISTS `{Elsewhere}`");
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.dc_child");
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.dc_keeper");
    }

    // The drop named the deploy's own database, so it failed there, or took a key of the same name to an unrelated table. #1106.
    [Test]
    public void AKeyInAnotherDatabase_StopsTheDropItWouldPrevent_BeforeAnythingIsDropped([Values(Gone, Kept)] string table, [Values] bool twin, [Values] bool whatIf)
    {
        ReferenceFromAnotherDatabase(table, table == Gone ? "id" : "b");
        if (twin)
        {
            Exec($"CREATE TABLE `{MainDb}`.dc_keeper (id INT PRIMARY KEY) ENGINE=InnoDB");
            Exec($"CREATE TABLE `{MainDb}`.dc_child ({ReferencesTable}dc_keeper (id)) ENGINE=InnoDB");
        }
        var keys = KeysNamedDcFk();
        StopDeclaringColumnBAndTableGone();
        if (table == Gone) WriteFile("Tables", TableFileName(Kept), TableJson(Kept, "a", "b"));
        else WriteFile("Tables", TableFileName(Gone), TableJson(Gone, "a"));

        for (var run = 0; run < 2; run++)
        {
            var result = Deploy(expectSuccess: false, dropRemovedTables: true, whatIf: whatIf);
            Assert.Multiple(() =>
            {
                Assert.That(result.Log.Where(l => l != null), Has.Exactly(1).Contains($"foreign key `dc_fk` on `{Elsewhere}`.`dc_child`, in another database, references it")
                    .And.Contains(table == Gone ? $"table {Qualified(Gone)} is" : $"column {Qualified(Kept)}.b is"), string.Join("\n", result.Log));
                Assert.That(result.Log.Where(l => l != null), Has.None.Contains("DROP FOREIGN KEY"));
                Assert.That(result.Failure?.Error, Does.Contain("A foreign key in another database"));
                Assert.That(result.Audit.Where(r => r.Action is "destructive" or "dropped" or "wouldDrop"), Is.Empty, result.DescribeAudit());
                Assert.That(KeysNamedDcFk(), Is.EqualTo(keys), "every key is still there");
                Assert.That(ColumnExists(Kept, "b"), Is.True);
                Assert.That(RowCount(Gone), Is.EqualTo(1));
            });
        }
    }

    [Test]
    public void AKeyInAnotherDatabase_ToAColumnThatStays_StopsNothing()
    {
        ReferenceFromAnotherDatabase(Kept, "a");
        WritePackage("");
        WriteFile("Tables", TableFileName(Gone), TableJson(Gone, "a"));
        WriteFile("Tables", TableFileName(Kept), TableJson(Kept, "a"));
        Deploy(dropRemovedTables: true);
        Assert.Multiple(() =>
        {
            Assert.That(ColumnExists(Kept, "b"), Is.False);
            Assert.That(KeysNamedDcFk(), Is.EqualTo($"{Elsewhere}.dc_child to {Kept}"));
        });
    }

    [Test]
    public void ADriftCheck_CountsATableAKeyInAnotherDatabaseReferences()
    {
        ReferenceFromAnotherDatabase(Gone, "id");
        StopDeclaringColumnBAndTableGone();
        var drift = RunDrift(settings: new Dictionary<string, string> { ["DropTablesRemovedFromProduct"] = "true", ["KindleTheForge"] = "false" });
        Assert.Multiple(() =>
        {
            Assert.That(drift.ExitCode, Is.EqualTo(5), drift.Refusal ?? string.Join("\n", drift.Log));
            Assert.That(drift.Log.Where(l => l != null), Has.None.Contains("in another database"));
        });
    }

    private string ValueOfV() => Scalar($"SELECT CAST(v AS CHAR) FROM `{MainDb}`.{Typed}")?.ToString();

    private static Dictionary<string, string> Fail => new() { ["Target:DestructiveChangePolicy"] = "fail" };

    [TestCase("DECIMAL(18,4)", "1.2345", "DECIMAL(18,2)")]
    [TestCase("DATETIME(6)", "'2020-01-01 10:00:00.123456'", "DATE")]
    [TestCase("DOUBLE", "1.75", "INT")]
    [TestCase("BIGINT", "9007199254740993", "DOUBLE")]
    public void UnderFail_ATypeChangeThatLosesValuesIsRefusedAndTheValueKept(string from, string value, string to)
    {
        DeployTyped(from, value);
        var before = ValueOfV();
        WriteFile("Tables", $"{Typed}.json", TypedJson(to));
        try
        {
            var result = Deploy(expectSuccess: false, settings: Fail);
            Assert.Multiple(() =>
            {
                Assert.That(result.Failure?.Error, Does.Contain($"{MainDb}.{Typed}.v").And.Contain("without an error"), result.Failure?.Error);
                Assert.That(ValueOfV(), Is.EqualTo(before), "the value is untouched");
            });
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS `{MainDb}`.{Typed}");
        }
    }

    // A narrowing that a strict mode refuses for a value that does not fit loses nothing, so the gate lets it through and
    // the engine stops it; a widening loses nothing at all.
    [TestCase("INT", "5", "BIGINT")]
    [TestCase("VARCHAR(10)", "'abc'", "VARCHAR(50)")]
    [TestCase("DECIMAL(10,2)", "1.25", "DECIMAL(12,2)")]
    [TestCase("VARCHAR(10)", "'abc'", "VARCHAR(5)")]
    public void UnderFail_AChangeThatLosesNothingGoesAhead(string from, string value, string to)
    {
        DeployTyped(from, value);
        WriteFile("Tables", $"{Typed}.json", TypedJson(to));
        try
        {
            var result = Deploy(settings: Fail);
            Assert.That(result.Audit.Where(r => r.Action == "destructive"), Is.Empty);
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS `{MainDb}`.{Typed}");
        }
    }

    [TestCase("", ", \"GenerationExpression\": \"w + 1\", \"Generated\": \"STORED\"")]
    [TestCase(", \"GenerationExpression\": \"w + 40\", \"Generated\": \"STORED\"", "")]
    public void UnderFail_AColumnWhoseGeneratedStatusChangesIsRefused(string fromExtra, string toExtra)
    {
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.{Typed}");
        WritePackage("");
        WriteFile("Tables", $"{Typed}.json", TypedJson("INT", fromExtra));
        Deploy();
        Exec(fromExtra == "" ? $"INSERT INTO `{MainDb}`.{Typed} (w, v) VALUES (1, 41)" : $"INSERT INTO `{MainDb}`.{Typed} (w) VALUES (1)");
        var before = ValueOfV();
        WriteFile("Tables", $"{Typed}.json", TypedJson("INT", toExtra));
        try
        {
            var result = Deploy(expectSuccess: false, settings: Fail);
            Assert.Multiple(() =>
            {
                Assert.That(result.Failure?.Error, Does.Contain($"{MainDb}.{Typed}.v").And.Contain("replaced"), result.Failure?.Error);
                Assert.That(ValueOfV(), Is.EqualTo(before), "the stored value is kept");
            });
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS `{MainDb}`.{Typed}");
        }
    }

    // STRICT_TRANS_TABLES is strict only for a transactional table: on MyISAM the engine clamps, cuts, zeroes and substitutes
    // instead of refusing, so a narrowing, a column made NOT NULL and a utf8 column moved to latin1 are all destructive there.
    // The utf8 column says so: on MySQL 5.7 and MariaDB 10.2-10.4 a new database defaults to latin1.
    [TestCase("VARCHAR(10)", "", "'abcdefg'", "VARCHAR(5)", "", true)]
    [TestCase("INT", "", "NULL", "INT", "", false)]
    [TestCase("VARCHAR(10)", ", \"CharacterSet\": \"utf8mb4\"", "'Ωmega'", "VARCHAR(10)", ", \"CharacterSet\": \"latin1\"", true)]
    public void UnderFail_WithoutAStrictModeANarrowingIsRefusedAndTheValueKept(string from, string fromExtra, string value, string to, string toExtra, bool toNullable)
    {
        const string myIsam = ", \"Engine\": \"MyISAM\"";
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.{Typed}");
        WritePackage("");
        WriteFile("Tables", $"{Typed}.json", TypedJson(from, fromExtra, myIsam));
        Deploy();
        Exec($"INSERT INTO `{MainDb}`.{Typed} (v) VALUES ({value})");
        var before = ValueOfV();
        WriteFile("Tables", $"{Typed}.json", TypedJson(to, toExtra, myIsam, toNullable));
        try
        {
            var result = Deploy(expectSuccess: false, settings: Fail);
            Assert.Multiple(() =>
            {
                Assert.That(result.Failure?.Error, Does.Contain($"{MainDb}.{Typed}.v").And.Contain("without an error"), result.Failure?.Error);
                Assert.That(ValueOfV(), Is.EqualTo(before), "the value is untouched");
            });
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS `{MainDb}`.{Typed}");
        }
    }

    // The classifier itself, against what MySQL 8.0 and MariaDB 11.4 were seen to do with data that does not fit (H3 P2),
    // strict and not. The live side is spelled as the catalog spells it, the declared side as a package does.
    [TestCase("decimal(18,4)", "DECIMAL(18,2)", 1, "loses")]
    [TestCase("decimal(18,2)", "DECIMAL(10,2)", 1, "fails")]
    [TestCase("decimal(18,2)", "DECIMAL(10,2)", 0, "loses")]
    [TestCase("decimal(10,2)", "NUMERIC(12,2)", 0, "none")]
    [TestCase("decimal(10,2)", "INT", 1, "loses")]
    [TestCase("datetime(6)", "DATETIME", 1, "loses")]
    [TestCase("datetime", "DATE", 1, "loses")]
    [TestCase("date", "DATETIME", 0, "none")]
    [TestCase("datetime", "TIMESTAMP", 1, "fails")]
    [TestCase("timestamp(6)", "TIMESTAMP(0)", 1, "loses")]
    [TestCase("time(6)", "TIME", 1, "loses")]
    [TestCase("double", "INT", 1, "loses")]
    [TestCase("double", "FLOAT", 1, "loses")]
    [TestCase("float", "DOUBLE", 1, "none")]
    [TestCase("int(11)", "BIGINT", 1, "none")]
    [TestCase("bigint", "INT", 1, "fails")]
    [TestCase("bigint(20)", "INT", 0, "loses")]
    [TestCase("int", "TINYINT UNSIGNED", 1, "fails")]
    [TestCase("int unsigned", "BIGINT", 0, "none")]
    [TestCase("int unsigned", "INT", 0, "loses")]
    [TestCase("int", "DECIMAL(5,2)", 1, "fails")]
    [TestCase("bigint", "DOUBLE", 1, "loses")]
    [TestCase("int", "VARCHAR(2)", 0, "loses")]
    [TestCase("int", "VARCHAR(20)", 0, "none")]
    [TestCase("varchar(10)", "VARCHAR(5)", 1, "fails")]
    [TestCase("varchar(10)", "VARCHAR(5)", 0, "loses")]
    [TestCase("varchar(10)", "TEXT", 0, "none")]
    [TestCase("text", "TINYTEXT", 0, "loses")]
    [TestCase("varchar(10)", "INT", 1, "fails")]
    [TestCase("varchar(10)", "INT", 0, "loses")]
    [TestCase("char(10)", "VARCHAR(10)", 0, "none")]
    [TestCase("enum('a','b')", "ENUM('a')", 1, "fails")]
    [TestCase("enum('a','b')", "ENUM('a')", 0, "loses")]
    [TestCase("enum('a','b')", "ENUM('b','a','c')", 0, "none")]
    [TestCase("tinyint(1)", "BOOLEAN", 0, "none")]
    [TestCase("longtext", "JSON", 0, "fails")]
    [TestCase("bit(1)", "BIT(8)", 1, "none")]
    [TestCase("bit(8)", "BIT(1)", 1, "fails")]
    [TestCase("year", "SMALLINT", 1, "none")]
    [TestCase("year", "INT", 1, "none")]
    [TestCase("year", "TINYINT", 1, "fails")]
    public void TheClassifierMatchesWhatTheEngineDoes(string from, string to, int strict, string expected)
    {
        var answer = Scalar($"SELECT SchemaSmith_ColumnChangeLoss('{from.Replace("'", "''")}', '{to.Replace("'", "''")}', {strict})")?.ToString();
        Assert.That(answer switch { "0" => "none", "1" => "fails", "2" => "loses", _ => answer }, Is.EqualTo(expected));
    }
}
