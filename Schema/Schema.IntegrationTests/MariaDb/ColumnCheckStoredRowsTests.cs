// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using MySqlConnector;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace Schema.IntegrationTests.MariaDb;

/// <summary>
/// A changed column-level check holds for the rows already in the table, as a changed table-level one does: MariaDB puts
/// it in place without reading them unless the statement copies the table. A row that breaks it fails the deploy and the
/// old check stays in force. Uses the suite's kindled database and isolates by object name.
/// </summary>
[Category("MariaDb")]
[Category("Integration")]
[TestFixture]
[NonParallelizable]
public class ColumnCheckStoredRowsTests
{
    private const string Table = "ccr_orders";
    private const int CheckFailed = 4025;
    private IDbConnection _connection;
    private string _db;
    private int _version;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _db = FixtureSetup.MainDb;
        _connection = DbConnectionFactory.ForPlatform(Platform.MariaDb).GetDbConnection(FixtureSetup.GetMainDbConnectionString());
        _connection.Open();
        _version = VersionHelper.ParsePatchComparable(Str("SELECT VERSION()"), Platform.MariaDb) ?? 0;
        if (_version < 100222)
            Assert.Ignore("A CHECK is skipped below MariaDB 10.2.22, where it cannot be read back; CheckConstraintGatingTests covers that.");
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _connection?.Close();
        _connection?.Dispose();
    }

    [SetUp]
    [TearDown]
    public void DropOwnObjects()
    {
        Exec("SET @ss_online_apply = NULL, @ss_rebuild_policy_mode = NULL");
        Exec($"DROP TABLE IF EXISTS `{_db}`.`{Table}`");
        Exec("DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()");
        Exec("DELETE FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID()");
    }

    private void Exec(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 300;
        cmd.ExecuteNonQuery();
    }

    private string Str(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        var r = cmd.ExecuteScalar();
        return r == null || r == DBNull.Value ? null : r.ToString();
    }

    private int Count(string sql) => Convert.ToInt32(Str(sql) ?? "0");

    private const string Plain = """{ "Name": "qty", "DataType": "INT", "Nullable": true }""";

    private static string Qty(string check, string comment = "") =>
        $$"""{ "Name": "qty", "DataType": "INT", "Nullable": true, "CheckExpression": "{{check}}", "Comment": "{{comment}}" }""";

    private static string Next(string expression) =>
        $$"""{ "Name": "nxt", "DataType": "INT", "Nullable": true, "GenerationExpression": "{{expression}}", "Generated": "VIRTUAL", "CheckExpression": "`nxt` > 2" }""";

    private void Deploy(string columns, bool whatIf = false)
    {
        var json = $$"""
            [{ "Name": "{{Table}}", "Engine": "InnoDB",
               "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, {{columns}} ],
               "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }]
            """;
        Exec($"CALL SchemaSmith_TableQuench('CcrTest', '{_db}', '{json.Replace("'", "''")}', {(whatIf ? 1 : 0)}, 0, 0)");
    }

    private void InsertRows() => Exec($"INSERT INTO `{_db}`.`{Table}` (id, qty) VALUES (1, 5), (2, 50)");

    private string Checks() => Str(
        "SELECT GROUP_CONCAT(CONCAT(CONSTRAINT_NAME, '=', CHECK_CLAUSE) ORDER BY CONSTRAINT_NAME SEPARATOR ';') " +
        $"FROM INFORMATION_SCHEMA.CHECK_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = '{_db}' AND TABLE_NAME = '{Table}'");

    private string ColumnFact(string fact, string column) => Str(
        $"SELECT {fact} FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = '{_db}' AND TABLE_NAME = '{Table}' AND COLUMN_NAME = '{column}'");

    private string Log() => Str("SELECT GROUP_CONCAT(Message ORDER BY Message SEPARATOR '\n') FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()") ?? "";

    private int Audits(string objectType, string action) => Count(
        $"SELECT COUNT(*) FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID() AND ObjectType = '{objectType}' AND ActionType = '{action}' AND ObjectName LIKE '%{Table}%'");

    private void NeedsAGeneratedColumnWithACheck()
    {
        if (_version < 100300) Assert.Ignore("MariaDB 10.2 refuses a generated column with a check of its own (4029).");
    }

    private void AssertTheRowsRefuse(string columns)
    {
        // Red before: the deploy succeeded, with the row that breaks the check still in the table.
        var refused = Assert.Throws<MySqlException>(() => Deploy(columns), "a stored row breaks the declared check");
        Assert.That(refused!.Number, Is.EqualTo(CheckFailed), refused.Message);
    }

    [TestCase("OFF")]
    [TestCase("PREFER")]
    public void AChangedCheck_ThatAStoredRowBreaks_FailsTheDeploy_AndTheOldCheckStays(string onlineApply)
    {
        Deploy(Qty("`qty` > 0"));
        InsertRows();
        Exec($"SET @ss_online_apply = '{onlineApply}'");

        AssertTheRowsRefuse(Qty("`qty` > 10"));

        Assert.Multiple(() =>
        {
            Assert.That(Checks(), Is.EqualTo("qty=`qty` > 0"), "the old check is in force");
            Assert.That(Audits("column", "modified"), Is.Zero, "nothing is reported as changed");
        });
    }

    [Test]
    public void AChangedCheck_WithOtherChanges_ThatAStoredRowBreaks_ChangesNothing()
    {
        Deploy(Qty("`qty` > 0") + """, { "Name": "note", "DataType": "VARCHAR(20)", "Nullable": true }""");
        InsertRows();

        AssertTheRowsRefuse(Qty("`qty` > 10", "units") + """, { "Name": "note", "DataType": "VARCHAR(20)", "Nullable": true, "Comment": "free text" }""");

        Assert.Multiple(() =>
        {
            Assert.That(Checks(), Is.EqualTo("qty=`qty` > 0"));
            Assert.That(ColumnFact("COLUMN_COMMENT", "qty"), Is.Empty);
            Assert.That(ColumnFact("COLUMN_COMMENT", "note"), Is.Empty);
        });
    }

    [Test]
    public void ACheckAddedToAColumn_ThatAStoredRowBreaks_FailsTheDeploy()
    {
        Deploy(Plain);
        InsertRows();

        AssertTheRowsRefuse(Qty("`qty` > 10"));

        Assert.That(Checks(), Is.Null);
    }

    [Test]
    public void AChangedCheck_ThatEveryRowPasses_IsPreviewedAndDeployed_AndARedeployLeavesIt()
    {
        Deploy(Qty("`qty` > 0"));
        InsertRows();

        Deploy(Qty("`qty` > 1"), whatIf: true);
        Assert.Multiple(() =>
        {
            Assert.That(Log(), Does.Contain("CHECK (`qty` > 1), ALGORITHM=COPY"), "the preview shows the statement the deploy runs");
            Assert.That(Checks(), Is.EqualTo("qty=`qty` > 0"), "and changes nothing");
        });

        Deploy(Qty("`qty` > 1"));
        Assert.Multiple(() =>
        {
            Assert.That(Checks(), Is.EqualTo("qty=`qty` > 1"));
            Assert.That(Audits("column", "modified"), Is.EqualTo(1));
        });

        Exec("DELETE FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID()");
        Deploy(Qty("`qty` > 1"));
        Assert.That(Audits("column", "modified"), Is.Zero, "a redeploy does not copy the table again");
    }

    [Test]
    public void AColumnChangedForAnotherReason_IsNotCopiedForItsUnchangedCheck()
    {
        Deploy(Qty("`qty` > 0"));
        InsertRows();

        Deploy(Qty("`qty` > 0", "units"));

        Assert.Multiple(() =>
        {
            Assert.That(ColumnFact("COLUMN_COMMENT", "qty"), Is.EqualTo("units"));
            Assert.That(Log(), Does.Contain("MODIFY COLUMN").And.Not.Contain("ALGORITHM=COPY"));
        });
    }

    [Test]
    public void UnderRequire_ItRunsAsACopyWithoutALock_OrIsRefusedWhereThereIsNone()
    {
        Deploy(Qty("`qty` > 0"));
        InsertRows();
        Exec("SET @ss_online_apply = 'REQUIRE'");

        if (_version >= 110200)
        {
            Deploy(Qty("`qty` > 1"));
            Assert.Multiple(() =>
            {
                Assert.That(Checks(), Is.EqualTo("qty=`qty` > 1"));
                Assert.That(Log(), Does.Contain("(online: ALGORITHM=COPY, LOCK=NONE)"));
            });
            return;
        }

        var refused = Assert.Throws<MySqlException>(() => Deploy(Qty("`qty` > 1")));
        Assert.Multiple(() =>
        {
            Assert.That(refused!.Message, Does.Contain("OnlineApply is Require"));
            Assert.That(Checks(), Is.EqualTo("qty=`qty` > 0"));
        });
    }

    [Test]
    public void ANewExpressionForAVirtualColumn_WhoseValuesBreakItsCheck_FailsTheDeploy()
    {
        NeedsAGeneratedColumnWithACheck();
        Deploy(Plain + ", " + Next("`qty` + 1"));
        InsertRows();

        AssertTheRowsRefuse(Plain + ", " + Next("`qty` - 4"));

        Assert.That(ColumnFact("GENERATION_EXPRESSION", "nxt"), Does.Contain("+"), "the old expression stays");
    }

    private static string Added(string rest) => $$""", { "Name": "extra", "DataType": "INT", {{rest}} }""";

    [TestCase("\"Nullable\": false, \"Default\": \"1\", \"CheckExpression\": \"`extra` > 5\"", TestName = "ANewColumn_WhoseDefaultBreaksItsCheck_IsRefused")]
    [TestCase("\"Nullable\": true, \"CheckExpression\": \"`extra` IS NOT NULL\"", TestName = "ANewColumn_WhoseNullBreaksItsCheck_IsRefused")]
    [TestCase("\"Nullable\": true, \"CheckExpression\": \"COALESCE(`extra`, `qty`) > 10\"", TestName = "ANewColumn_WhoseCheckReadsAnotherColumn_IsRefused")]
    [TestCase("\"Nullable\": true, \"GenerationExpression\": \"`qty` - 5\", \"Generated\": \"VIRTUAL\", \"CheckExpression\": \"`extra` > 0\"", TestName = "ANewGeneratedColumn_WhoseValuesBreakItsCheck_IsRefused")]
    public void ANewColumn_ThatTheStoredRowsBreak_FailsTheDeploy_AndIsNotAdded(string column)
    {
        if (column.Contains("GenerationExpression")) NeedsAGeneratedColumnWithACheck();
        Deploy(Plain);
        InsertRows();

        AssertTheRowsRefuse(Plain + Added(column));

        Assert.Multiple(() =>
        {
            Assert.That(ColumnFact("COLUMN_NAME", "extra"), Is.Null);
            Assert.That(Audits("column", "created"), Is.Zero, "nothing is reported as added");
        });
    }

    [TestCase("\"Nullable\": false, \"Default\": \"7\", \"CheckExpression\": \"`extra` > 5\"", true, TestName = "ANewColumn_WhoseDefaultPasses_IsAddedByACopy")]
    [TestCase("\"Nullable\": true, \"CheckExpression\": \"`extra` > 5\"", false, TestName = "ANewColumn_ThatStartsNull_IsAddedWithoutACopy")]
    public void ANewColumn_ThatEveryRowPasses_IsAdded(string column, bool copied)
    {
        Deploy(Plain);
        InsertRows();
        Deploy(Plain + Added(column), whatIf: true);
        Assert.That(Log().Contains("ALGORITHM=COPY"), Is.EqualTo(copied), "the preview shows the statement the deploy runs");
        Exec("DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()");

        Deploy(Plain + Added(column));

        Assert.Multiple(() =>
        {
            Assert.That(Checks(), Is.EqualTo("extra=`extra` > 5"));
            Assert.That(Log().Contains("ALGORITHM=COPY"), Is.EqualTo(copied));
            Assert.That(Assert.Throws<MySqlException>(() => Exec($"UPDATE `{_db}`.`{Table}` SET extra = 1"))!.Number, Is.EqualTo(CheckFailed), "the check is in force");
        });
    }

    [TestCase("null", 1, true, TestName = "AJsonNotNullColumnWithoutADefault_OnATableWithRows_Warns")]
    [TestCase("null", 0, false, TestName = "AJsonNotNullColumnWithoutADefault_OnAnEmptyTable_DoesNotWarn")]
    [TestCase("\"'{}'\"", 1, false, TestName = "AJsonNotNullColumnWithADefault_DoesNotWarn")]
    public void ANewJsonColumn_SaysWhatTheStoredRowsGet(string defaultValue, int rows, bool warned)
    {
        Deploy(Plain);
        if (rows > 0) InsertRows();
        var column = $$""", { "Name": "doc", "DataType": "JSON", "Nullable": false, "Default": {{defaultValue}} }""";

        foreach (var whatIf in new[] { true, false })
        {
            Exec("DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()");
            Deploy(Plain + column, whatIf);
            Assert.That(Log().Contains($"WARNING: {Table}.doc is a new JSON column"), Is.EqualTo(warned), whatIf ? "preview" : "deploy");
        }
        if (rows > 0)
            Assert.That(Count($"SELECT COUNT(*) FROM `{_db}`.`{Table}` WHERE NOT JSON_VALID(doc)"), Is.EqualTo(warned ? 2 : 0), "the warning is there exactly when the rows hold no valid JSON");
    }

    [Test]
    public void AColumnThatBecomesGenerated_WhoseValuesBreakItsCheck_KeepsItsValues()
    {
        NeedsAGeneratedColumnWithACheck();
        Deploy(Plain + """, { "Name": "nxt", "DataType": "INT", "Nullable": true, "CheckExpression": "`nxt` > 2" }""");
        Exec($"INSERT INTO `{_db}`.`{Table}` (id, qty, nxt) VALUES (1, 5, 77)");

        AssertTheRowsRefuse(Plain + ", " + Next("`qty` - 4"));

        Assert.That(Count($"SELECT nxt FROM `{_db}`.`{Table}` WHERE id = 1"), Is.EqualTo(77), "the column was not dropped");
    }

    [Test]
    public void ATableLevelCheckNamedLikeTheColumn_StaysWhenAStoredRowRefusesTheColumnsOwn()
    {
        DeployATableLevelCheckNamedLikeTheColumn();

        AssertTheRowsRefuse(Qty("`qty` > 10"));
        Assert.Multiple(() =>
        {
            Assert.That(Checks(), Is.EqualTo("qty=`qty` > 0"), "it goes only with the statement that replaces it");
            Assert.That(Audits("constraint", "dropped"), Is.Zero);
        });

        Deploy(Qty("`qty` > 1"));
        Assert.Multiple(() =>
        {
            Assert.That(Checks(), Is.EqualTo("qty=`qty` > 1"));
            Assert.That(Audits("constraint", "dropped"), Is.EqualTo(1));
        });
    }

    [Test]
    public void ATableLevelCheckNamedLikeTheColumn_IsNotDroppedAgainAfterARebuild()
    {
        DeployATableLevelCheckNamedLikeTheColumn();
        Exec("SET @ss_rebuild_policy_mode = 'ALWAYS'");

        // Red before: "Can't DROP CONSTRAINT `qty`; check that it exists", after the table had been rebuilt.
        Deploy(Qty("`qty` > 1"));

        Assert.That(Checks(), Is.EqualTo("qty=`qty` > 1"));
    }

    private void DeployATableLevelCheckNamedLikeTheColumn()
    {
        if (_version < 100500) Assert.Ignore("CHECK_CONSTRAINTS.LEVEL, which tells the two apart, is MariaDB 10.5+");
        Deploy(Plain);
        InsertRows();
        Exec($"ALTER TABLE `{_db}`.`{Table}` ADD CONSTRAINT `qty` CHECK (`qty` > 0)");
    }
}
