// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using Newtonsoft.Json;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Domain.MariaDb;
using Schema.Domain.MySQL;

namespace Schema.IntegrationTests.MariaDb;

/// <summary>
/// MariaDB enforces CHECK constraints from 10.2.1, but INFORMATION_SCHEMA.CHECK_CONSTRAINTS, which every read of a
/// deployed check needs, arrived in 10.2.22. Below it a declared CHECK degrades through the unsupported-feature policy,
/// as it does on MySQL before 8.0.16. On a server that has the view, 10.2.21 and 10.2.22 are simulated with the patch
/// override; the floor sweep's 10.2.13 and 10.2.21 bands are genuinely below it, so they run without one.
/// </summary>
[Category("MariaDb")]
[Category("Integration")]
[TestFixture]
public class CheckConstraintGatingTests
{
    private const string TableName = "chk_gate_maria";
    private IDbConnection _connection = null!;
    private string _testDb = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _testDb = FixtureSetup.MainDb;
        _connection = DbConnectionFactory.ForPlatform(Platform.MariaDb).GetDbConnection(FixtureSetup.GetMainDbConnectionString());
        _connection.Open();
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _connection?.Close();
        _connection?.Dispose();
    }

    [SetUp]
    public void SetUp()
    {
        Reset();
        Exec($"DELETE FROM SchemaSmith_ChangeAudit WHERE ObjectName LIKE '%{TableName}%'");
    }

    [TearDown]
    public void TearDown() => Reset();

    private void Reset()
    {
        Exec("SET @schemasmith_version_patch_override = NULL");
        Exec("SET @schemasmith_unsupported_policy = NULL");
        Exec($"DROP TABLE IF EXISTS `{_testDb}`.`{TableName}`");
    }

    // A real server below 10.2.22 is already there; telling it 10.2.21 would claim a patch it may not be.
    private void SimulateBelow10222()
    {
        if (Scalar("SELECT SchemaSmith_ServerVersionPatchNum()") >= 100222)
            Exec("SET @schemasmith_version_patch_override = 100221");
    }

    private void Exec(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private long Scalar(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        var result = cmd.ExecuteScalar();
        return result == null || result == DBNull.Value ? 0 : Convert.ToInt64(result);
    }

    private void Deploy() => DeployTable(columnCheck: false);

    private void DeployColumnCheck() => DeployTable(columnCheck: true);

    private void DeployTable(bool columnCheck)
    {
        var table = new MySqlTable
        {
            Name = $"`{TableName}`",
            Engine = "InnoDB",
            Columns =
            [
                new MySqlColumn { Name = "`id`", DataType = "INT", Nullable = false },
                new MariaDbColumn { Name = "`qty`", DataType = "INT", Nullable = true, CheckExpression = columnCheck ? "`qty` >= 0" : null }
            ],
            Indexes = [new Schema.Domain.Index { Name = $"`pk_{TableName}`", PrimaryKey = true, Unique = true, IndexColumns = "`id`" }],
            CheckConstraints = columnCheck ? [] : [new CheckConstraint { Name = $"`CK_{TableName}_pos`", Expression = "`qty` >= 0" }]
        };
        var json = ("[" + JsonConvert.SerializeObject(table) + "]").Replace("'", "''");
        Exec($"CALL SchemaSmith_TableQuench('CheckGatingMaria', '{_testDb}', '{json}', 0, 0, 0)");
    }

    private long LiveCheckCount() => Scalar(
        $"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS WHERE TABLE_SCHEMA = '{_testDb}' AND TABLE_NAME = '{TableName}' AND CONSTRAINT_TYPE = 'CHECK'");

    private long CheckAuditCount(string actionType) => Scalar(
        $"SELECT COUNT(*) FROM SchemaSmith_ChangeAudit WHERE ActionType = '{actionType}' AND ObjectName LIKE '%CK_{TableName}%'");

    [Test]
    public void Below10222_Warn_DeploysTheTableWithoutTheCheck_AndRedeploysQuietly()
    {
        SimulateBelow10222();

        Deploy();
        Assert.DoesNotThrow(Deploy, "a redeploy below 10.2.22 must not read the CHECK_CONSTRAINTS view");

        Assert.Multiple(() =>
        {
            Assert.That(Scalar($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = '{_testDb}' AND TABLE_NAME = '{TableName}'"),
                Is.EqualTo(1), "the table must deploy");
            Assert.That(LiveCheckCount(), Is.Zero, "the check must be skipped below 10.2.22");
            Assert.That(CheckAuditCount("downgraded"), Is.GreaterThanOrEqualTo(1), "the skip must be recorded as a downgrade");
            Assert.That(CheckAuditCount("created"), Is.Zero);
        });
    }

    private long ColumnAuditCount(string actionType) => Scalar(
        $"SELECT COUNT(*) FROM SchemaSmith_ChangeAudit WHERE ActionType = '{actionType}' AND ObjectName LIKE '%{TableName}%qty%'");

    // A column's own check rides its definition. Below 10.2.22 it cannot be read back, so it is skipped as a table's check
    // is; carried in the definition, it re-applied the column on every deploy against a live check it could not see.
    [Test]
    public void Below10222_Warn_AColumnCheck_IsSkippedAndRecorded_AndARedeployLeavesTheColumn()
    {
        SimulateBelow10222();

        DeployColumnCheck();
        Exec($"DELETE FROM SchemaSmith_ChangeAudit WHERE ObjectName LIKE '%{TableName}%'");
        DeployColumnCheck();

        Assert.Multiple(() =>
        {
            Assert.That(LiveCheckCount(), Is.Zero, "the column's check must be skipped below 10.2.22");
            Assert.That(ColumnAuditCount("downgraded"), Is.EqualTo(1), "the skip must be recorded as a downgrade on each deploy");
            Assert.That(ColumnAuditCount("modified"), Is.Zero, "a redeploy must leave the column alone");
        });
    }

    [Test]
    public void Below10222_Fail_AColumnCheck_AbortsNamingTheMariaDbVersion()
    {
        SimulateBelow10222();
        Exec("SET @schemasmith_unsupported_policy = 'fail'");

        Assert.That(DeployColumnCheck, Throws.Exception.With.Message.Contains("MariaDB 10.2.22"));
        Assert.That(Scalar($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = '{_testDb}' AND TABLE_NAME = '{TableName}'"),
            Is.Zero, "the refusal comes before anything is created");
    }

    [Test]
    public void Below10222_Fail_AbortsNamingTheMariaDbVersion()
    {
        SimulateBelow10222();
        Exec("SET @schemasmith_unsupported_policy = 'fail'");

        Assert.That(Deploy, Throws.Exception.With.Message.Contains("MariaDB 10.2.22"));
    }

    // The server enforces these checks and cannot say what they are, so nothing SchemaSmith removes can be put back.
    private void MakeTheTable(string qty = "INT NULL", string more = "") =>
        Exec($"CREATE TABLE `{_testDb}`.`{TableName}` (`id` INT NOT NULL, `qty` {qty}{more}, CONSTRAINT `pk_{TableName}` PRIMARY KEY (`id`)) ENGINE=InnoDB");

    private void DeployWithout(string qtyType = "INT", string rebuild = "", bool whatIf = false) =>
        Exec($"CALL SchemaSmith_TableQuench('CheckGatingMaria', '{_testDb}', '[{{ \"Name\": \"`{TableName}`\", {rebuild} \"Engine\": \"InnoDB\", \"Columns\": [ "
             + $"{{ \"Name\": \"`id`\", \"DataType\": \"INT\", \"Nullable\": false }}, {{ \"Name\": \"`qty`\", \"DataType\": \"{qtyType}\", \"Nullable\": true }} ], "
             + $"\"Indexes\": [ {{ \"Name\": \"PRIMARY\", \"PrimaryKey\": true, \"Unique\": true, \"IndexColumns\": \"`id`\" }} ] }}]', {(whatIf ? 1 : 0)}, 0, 0)");

    private void AssertNegativeQtyIsRefused() =>
        Assert.That(() => Exec($"INSERT INTO `{_testDb}`.`{TableName}` (`id`, `qty`) VALUES (9, -1)"), Throws.Exception, "the check must still be in force");

    private string QtyType()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = $"SELECT DATA_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = '{_testDb}' AND TABLE_NAME = '{TableName}' AND COLUMN_NAME = 'qty'";
        return $"{cmd.ExecuteScalar()}";
    }

    private void DeployTheRename(string newName = "amount", bool declared = false, bool whatIf = false) =>
        Exec($"CALL SchemaSmith_TableQuench('CheckGatingMaria', '{_testDb}', '[{{ \"Name\": \"`{TableName}`\", \"Engine\": \"InnoDB\", \"Columns\": [ "
             + $"{{ \"Name\": \"`id`\", \"DataType\": \"INT\", \"Nullable\": false }}, {{ \"Name\": \"`{newName}`\", \"OldName\": \"`qty`\", \"DataType\": \"INT\", \"Nullable\": true"
             + (declared ? $", \"CheckExpression\": \"`{newName}` >= 0\"" : "")
             + $" }} ], \"Indexes\": [ {{ \"Name\": \"PRIMARY\", \"PrimaryKey\": true, \"Unique\": true, \"IndexColumns\": \"`id`\" }} ] }}]', {(whatIf ? 1 : 0)}, 0, 0)");

    // #1079: the rename restated the column without its check, which the server cannot read back, and said nothing.
    [TestCase("amount", false)]
    [TestCase("amount", true)]
    [TestCase("QTY", false)]
    public void Below10222_ARenameOfAColumnWithItsOwnCheck_IsRefused_AndThePreviewSaysSo(string newName, bool declared)
    {
        MakeTheTable("INT NULL CHECK (`qty` >= 0)");
        SimulateBelow10222();
        Exec("DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()");
        Exec("DELETE FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID()");

        DeployTheRename(newName, declared, whatIf: true);
        Assert.That(Scalar($"SELECT COUNT(*) FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID() AND ActionType = 'wouldRefuse' AND ObjectName = '{TableName}.qty'"), Is.EqualTo(1), "what ends the preview");
        Assert.That(Scalar($"SELECT COUNT(*) FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID() AND Message LIKE '%Would refuse to rename {TableName}.qty to {newName}:%'"), Is.EqualTo(1));

        Assert.That(() => DeployTheRename(newName, declared), Throws.Exception.With.Message.Contains("A renamed column has a CHECK this server cannot read back"));
        AssertNegativeQtyIsRefused();
    }

    [Test]
    public void Below10222_ARenameOfAColumnThatOnlyATablesCheckReads_GoesAhead_AndTheCheckFollows()
    {
        MakeTheTable(more: $", CONSTRAINT `CK_{TableName}_live` CHECK (`qty` >= 0)");
        SimulateBelow10222();

        DeployTheRename();

        Assert.That(() => Exec($"INSERT INTO `{_testDb}`.`{TableName}` (`id`, `amount`) VALUES (9, -1)"), Throws.Exception, "the check must still be in force");
    }

    private long LoggedColumnChanges() => Scalar(
        $"SELECT COUNT(*) FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID() AND Message LIKE '%{TableName}%MODIFY COLUMN%'");

    private long LoggedCheckRemovals(bool whatIf, string column = ".") => Scalar(
        $"SELECT COUNT(*) FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID() AND Message LIKE '%{TableName}`{column}%{(whatIf ? "would drop" : "drops")} its CHECK (%>= 0%'");

    // From 10.2.22 a column's own check is the column's CheckExpression, so one the package does not declare is removed. The log has
    // to name it, also when the column is renamed.
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void From10222_AColumnsUndeclaredCheck_IsRemoved_AndTheLogNamesIt_RenamedOrNot(bool renamed, bool whatIf)
    {
        if (Scalar("SELECT SchemaSmith_ServerVersionPatchNum()") < 100222) Assert.Ignore("Needs MariaDB 10.2.22 or later.");
        MakeTheTable("INT NULL COMMENT 'it''s' CHECK (`qty` >= 0)");
        Exec("DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()");

        if (renamed) DeployTheRename(whatIf: whatIf);
        else DeployWithout(whatIf: whatIf);

        Assert.Multiple(() =>
        {
            Assert.That(LoggedColumnChanges(), Is.EqualTo(1), "the log shows the change to the column");
            Assert.That(LoggedCheckRemovals(whatIf), Is.EqualTo(1), "the log names the check");
            Assert.That(LiveCheckCount(), Is.EqualTo(whatIf ? 1 : 0));
        });
    }

    [Test]
    public void From10222_ARenameKeepsTheCheckTheColumnDeclares()
    {
        if (Scalar("SELECT SchemaSmith_ServerVersionPatchNum()") < 100222) Assert.Ignore("Needs MariaDB 10.2.22 or later.");
        MakeTheTable("INT NULL CHECK (`qty` >= 0)");
        Exec("DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()");

        DeployTheRename(declared: true);

        Assert.That(LoggedCheckRemovals(false), Is.Zero, "nothing is dropped");
        Assert.That(() => Exec($"INSERT INTO `{_testDb}`.`{TableName}` (`id`, `amount`) VALUES (9, -1)"), Throws.Exception, "the check must still be in force");
    }

    // The rename restates the column with its check, so the rest of its definition has to come along: nothing is left to modify.
    [TestCase("INT NOT NULL DEFAULT 3", "\"DataType\": \"INT\", \"Nullable\": false, \"Default\": \"3\"")]
    [TestCase("VARCHAR(20) NULL DEFAULT 'it''s' COMMENT 'c'", "\"DataType\": \"VARCHAR(20)\", \"Nullable\": true, \"Default\": \"''it''''s''\", \"Comment\": \"c\"")]
    [TestCase("TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP", "\"DataType\": \"TIMESTAMP\", \"Nullable\": false, \"Default\": \"CURRENT_TIMESTAMP\", \"OnUpdateCurrentTimestamp\": \"CURRENT_TIMESTAMP\"")]
    public void From10222_ARenameOfAColumnWithACheck_KeepsTheRestOfItsDefinition(string live, string declared)
    {
        if (Scalar("SELECT SchemaSmith_ServerVersionPatchNum()") < 100222) Assert.Ignore("Needs MariaDB 10.2.22 or later.");
        if (live.StartsWith("TIMESTAMP", StringComparison.Ordinal) && Scalar("SELECT SchemaSmith_ServerVersionPatchNum()") < 100300)
            Assert.Ignore("MariaDB 10.2 refuses a check on a column whose default is not a constant (error 4029).");
        MakeTheTable($"{live} CHECK (`qty` <> '0')");
        Exec("DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()");

        Exec($"CALL SchemaSmith_TableQuench('CheckGatingMaria', '{_testDb}', '[{{ \"Name\": \"`{TableName}`\", \"Engine\": \"InnoDB\", \"Columns\": [ "
             + $"{{ \"Name\": \"`id`\", \"DataType\": \"INT\", \"Nullable\": false }}, {{ \"Name\": \"`amount`\", \"OldName\": \"`qty`\", {declared}, \"CheckExpression\": \"`amount` <> ''0''\" }} ], "
             + "\"Indexes\": [ { \"Name\": \"PRIMARY\", \"PrimaryKey\": true, \"Unique\": true, \"IndexColumns\": \"`id`\" } ] }]', 0, 0, 0)");

        Assert.Multiple(() =>
        {
            Assert.That(LoggedColumnChanges(), Is.Zero, "the rename left nothing to modify");
            Assert.That(LiveCheckCount(), Is.EqualTo(1));
        });
    }

    // RENAME COLUMN leaves the check listed under the old column name, by which the server does not drop it (1091).
    [TestCase("", "", "")]
    [TestCase("`low`", "", " AND `qty` > `low`")]
    [TestCase("", "`high`", " AND `qty` < `high`")]
    // The package also changes the column, so its MODIFY takes the check along.
    [TestCase("", "", "", "BIGINT")]
    [TestCase("`low`", "", " AND `qty` > `low`", "BIGINT")]
    // Also where the table keeps its undeclared checks.
    [TestCase("", "", "", "BIGINT", true)]
    [TestCase("`low`", "", " AND `qty` > `low`", "BIGINT", true)]
    public void From1005_AnUndeclaredCheckOfAColumnRenamedByHand_IsRemoved_AndThePreviewNamesIt(string before, string after, string more, string type = "INT", bool kept = false)
    {
        if (Scalar("SELECT SchemaSmith_SupportsRenameColumn()") == 0) Assert.Ignore("Needs RENAME COLUMN, MariaDB 10.5.2 or later.");
        Exec($"CREATE TABLE `{_testDb}`.`{TableName}` (`id` INT NOT NULL{Sql(before)}, `qty` INT NULL CHECK (`qty` >= 0{more}){Sql(after)}, CONSTRAINT `pk_{TableName}` PRIMARY KEY (`id`)) ENGINE=InnoDB");
        Exec($"INSERT INTO `{_testDb}`.`{TableName}` (`id`, `qty`) VALUES (1, 5)");
        Exec($"ALTER TABLE `{_testDb}`.`{TableName}` RENAME COLUMN `qty` TO `amount`");
        static string Sql(string name) => name == "" ? "" : $", {name} INT NULL";
        static string Json(string name, string type = "INT") => name == "" ? "" : $", {{ \"Name\": \"{name}\", \"DataType\": \"{type}\", \"Nullable\": true }}";
        void Deploy(bool whatIf) => Exec($"CALL SchemaSmith_TableQuench('CheckGatingMaria', '{_testDb}', '[{{ \"Name\": \"`{TableName}`\",{(kept ? " \"DropCheckConstraintsRemovedFromProduct\": false," : "")} \"Engine\": \"InnoDB\", \"Columns\": [ "
             + "{ \"Name\": \"`id`\", \"DataType\": \"INT\", \"Nullable\": false }" + Json(before) + Json("`amount`", type) + Json(after)
             + $" ], \"Indexes\": [ {{ \"Name\": \"PRIMARY\", \"PrimaryKey\": true, \"Unique\": true, \"IndexColumns\": \"`id`\" }} ] }}]', {(whatIf ? 1 : 0)}, 0, 0)");

        foreach (var whatIf in new[] { true, false })
        {
            Exec("DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()");
            Exec("DELETE FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID()");
            Deploy(whatIf);
            Assert.Multiple(() =>
            {
                Assert.That(LoggedCheckRemovals(whatIf, before + after == "" ? ".`amount`" : ""), Is.EqualTo(1), "the log names the check");
                Assert.That(Scalar("SELECT COUNT(*) FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID() AND Message LIKE '%DROP CONSTRAINT%'"), Is.Zero, "not a statement the server refuses");
                Assert.That(Scalar($"SELECT COUNT(*) FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID() AND ObjectType = 'constraint' AND ActionType = '{(whatIf ? "wouldDrop" : "dropped")}'"), Is.EqualTo(1), "the summary counts it once");
                Assert.That(LiveCheckCount(), Is.EqualTo(whatIf ? 1 : 0));
                Assert.That(Scalar($"SELECT COUNT(*) FROM `{_testDb}`.`{TableName}` WHERE `amount` = 5"), Is.EqualTo(1));
            });
        }
    }

    // The server does not drop a column's own check by name (1091), so with the column kept the check has to stay too.
    [Test]
    public void From10222_AKeptColumnThePackageDoesNotHave_KeepsItsOwnCheck()
    {
        if (Scalar("SELECT SchemaSmith_ServerVersionPatchNum()") < 100222) Assert.Ignore("Needs MariaDB 10.2.22 or later.");
        MakeTheTable("INT NULL CHECK (`qty` >= 0)", ", CONSTRAINT `ck_extra` CHECK (`id` < 100)");

        foreach (var whatIf in new[] { 1, 0 })
        {
            Exec("DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()");
            Exec($"CALL SchemaSmith_TableQuench('CheckGatingMaria', '{_testDb}', '[{{ \"Name\": \"`{TableName}`\", \"DropColumnsRemovedFromProduct\": false, \"Engine\": \"InnoDB\", \"Columns\": [ "
                 + "{ \"Name\": \"`id`\", \"DataType\": \"INT\", \"Nullable\": false } ], "
                 + $"\"Indexes\": [ {{ \"Name\": \"PRIMARY\", \"PrimaryKey\": true, \"Unique\": true, \"IndexColumns\": \"`id`\" }} ] }}]', {whatIf}, 0, 0)");
            Assert.Multiple(() =>
            {
                Assert.That(Scalar("SELECT COUNT(*) FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID() AND Message LIKE '%DROP CONSTRAINT `qty`%'"), Is.Zero);
                Assert.That(LiveCheckCount(), Is.EqualTo(1 + whatIf), "the table's own undeclared check still goes");
            });
        }
        Assert.That(() => Exec($"INSERT INTO `{_testDb}`.`{TableName}` (`id`, `qty`) VALUES (9, -1)"), Throws.Exception, "the check must still be in force");
    }

    [Test]
    public void From1005_AKeptCheckOfAColumnRenamedByHand_Stays_WhereNothingChangesTheColumn()
    {
        if (Scalar("SELECT SchemaSmith_SupportsRenameColumn()") == 0) Assert.Ignore("Needs RENAME COLUMN, MariaDB 10.5.2 or later.");
        MakeTheTable("INT NULL CHECK (`qty` >= 0)");
        Exec($"ALTER TABLE `{_testDb}`.`{TableName}` RENAME COLUMN `qty` TO `amount`");

        foreach (var whatIf in new[] { 1, 0 })
        {
            Exec("DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()");
            Exec($"CALL SchemaSmith_TableQuench('CheckGatingMaria', '{_testDb}', '[{{ \"Name\": \"`{TableName}`\", \"DropCheckConstraintsRemovedFromProduct\": false, \"Engine\": \"InnoDB\", \"Columns\": [ "
                 + "{ \"Name\": \"`id`\", \"DataType\": \"BIGINT\", \"Nullable\": false }, { \"Name\": \"`amount`\", \"DataType\": \"INT\", \"Nullable\": true } ], "
                 + $"\"Indexes\": [ {{ \"Name\": \"PRIMARY\", \"PrimaryKey\": true, \"Unique\": true, \"IndexColumns\": \"`id`\" }} ] }}]', {whatIf}, 0, 0)");
            Assert.Multiple(() =>
            {
                Assert.That(LoggedCheckRemovals(whatIf == 1, ""), Is.Zero);
                Assert.That(LiveCheckCount(), Is.EqualTo(1));
            });
        }
    }

    [TestCase("`amount` >= 0")]
    [TestCase("`amount` >= 1")]
    public void From1005_ADeclaredCheckOfAColumnRenamedByHand_Stays_AndTheLogDoesNotSayItGoes(string declared)
    {
        if (Scalar("SELECT SchemaSmith_SupportsRenameColumn()") == 0) Assert.Ignore("Needs RENAME COLUMN, MariaDB 10.5.2 or later.");
        MakeTheTable("INT NULL CHECK (`qty` >= 0)");
        Exec($"ALTER TABLE `{_testDb}`.`{TableName}` RENAME COLUMN `qty` TO `amount`");

        foreach (var whatIf in new[] { 1, 0 })
        {
            Exec("DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()");
            Exec($"CALL SchemaSmith_TableQuench('CheckGatingMaria', '{_testDb}', '[{{ \"Name\": \"`{TableName}`\", \"Engine\": \"InnoDB\", \"Columns\": [ "
                 + $"{{ \"Name\": \"`id`\", \"DataType\": \"INT\", \"Nullable\": false }}, {{ \"Name\": \"`amount`\", \"DataType\": \"INT\", \"Nullable\": true, \"CheckExpression\": \"{declared}\" }} ], "
                 + $"\"Indexes\": [ {{ \"Name\": \"PRIMARY\", \"PrimaryKey\": true, \"Unique\": true, \"IndexColumns\": \"`id`\" }} ] }}]', {whatIf}, 0, 0)");
            Assert.Multiple(() =>
            {
                Assert.That(LoggedCheckRemovals(whatIf == 1, ""), Is.Zero);
                Assert.That(LiveCheckCount(), Is.EqualTo(1));
            });
        }
        Assert.That(() => Exec($"INSERT INTO `{_testDb}`.`{TableName}` (`id`, `amount`) VALUES (9, -1)"), Throws.Exception, "the check must still be in force");
    }

    [Test]
    public void From1005_AJsonColumnRenamedByHand_KeepsTheServersOwnCheck_AndThePreviewDoesNotSayItGoes()
    {
        if (Scalar("SELECT SchemaSmith_SupportsRenameColumn()") == 0) Assert.Ignore("Needs RENAME COLUMN, MariaDB 10.5.2 or later.");
        Exec($"CREATE TABLE `{_testDb}`.`{TableName}` (`id` INT NOT NULL, `qty` JSON NULL, CONSTRAINT `pk_{TableName}` PRIMARY KEY (`id`)) ENGINE=InnoDB");
        Exec($"ALTER TABLE `{_testDb}`.`{TableName}` RENAME COLUMN `qty` TO `doc`");

        foreach (var whatIf in new[] { 1, 0 })
        {
            Exec("DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()");
            Exec($"CALL SchemaSmith_TableQuench('CheckGatingMaria', '{_testDb}', '[{{ \"Name\": \"`{TableName}`\", \"Engine\": \"InnoDB\", \"Columns\": [ "
                 + "{ \"Name\": \"`id`\", \"DataType\": \"INT\", \"Nullable\": false }, { \"Name\": \"`doc`\", \"DataType\": \"JSON\", \"Nullable\": true } ], "
                 + $"\"Indexes\": [ {{ \"Name\": \"PRIMARY\", \"PrimaryKey\": true, \"Unique\": true, \"IndexColumns\": \"`id`\" }} ] }}]', {whatIf}, 0, 0)");
            Assert.Multiple(() =>
            {
                Assert.That(Scalar("SELECT COUNT(*) FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID() AND (Message LIKE '%drop its CHECK%' OR Message LIKE '%drops its CHECK%' OR Message LIKE '%DROP CONSTRAINT%')"), Is.Zero);
                Assert.That(LiveCheckCount(), Is.EqualTo(1));
            });
        }
    }

    // The deploy has renamed the columns when it writes the line, and the preview has not.
    [Test]
    public void From10222_TheRemovedCheckOfARenamedColumn_ReadsAlikeInThePreviewAndTheDeploy()
    {
        if (Scalar("SELECT SchemaSmith_ServerVersionPatchNum()") < 100222) Assert.Ignore("Needs MariaDB 10.2.22 or later.");
        Exec($"CREATE TABLE `{_testDb}`.`{TableName}` (`id` INT NOT NULL, `low` INT NULL, `qty` INT NULL CHECK (`qty` >= `low`), CONSTRAINT `pk_{TableName}` PRIMARY KEY (`id`)) ENGINE=InnoDB");

        foreach (var whatIf in new[] { true, false })
        {
            Exec("DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()");
            Exec("DELETE FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID()");
            Exec($"CALL SchemaSmith_TableQuench('CheckGatingMaria', '{_testDb}', '[{{ \"Name\": \"`{TableName}`\", \"Engine\": \"InnoDB\", \"Columns\": [ "
                 + "{ \"Name\": \"`id`\", \"DataType\": \"INT\", \"Nullable\": false }, { \"Name\": \"`floor`\", \"OldName\": \"`low`\", \"DataType\": \"INT\", \"Nullable\": true }, "
                 + "{ \"Name\": \"`amount`\", \"OldName\": \"`qty`\", \"DataType\": \"INT\", \"Nullable\": true } ], "
                 + $"\"Indexes\": [ {{ \"Name\": \"PRIMARY\", \"PrimaryKey\": true, \"Unique\": true, \"IndexColumns\": \"`id`\" }} ] }}]', {(whatIf ? 1 : 0)}, 0, 0)");
            Assert.That(Scalar($"SELECT COUNT(*) FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID() AND Message = "
                               + $"'  `{TableName}`.`amount` (renamed from `qty`) {(whatIf ? "would drop" : "drops")} its CHECK (`amount` >= `floor`), which the package does not declare'"), Is.EqualTo(1));
        }
    }

    // The renamed column's check reads another column that is renamed too.
    [Test]
    public void From10222_ACheckOverTwoRenamedColumns_IsDeployedOverBothNewNames()
    {
        if (Scalar("SELECT SchemaSmith_ServerVersionPatchNum()") < 100222) Assert.Ignore("Needs MariaDB 10.2.22 or later.");
        Exec($"CREATE TABLE `{_testDb}`.`{TableName}` (`id` INT NOT NULL, `low` INT NULL, `qty` INT NULL CHECK (`qty` >= `low`), CONSTRAINT `pk_{TableName}` PRIMARY KEY (`id`)) ENGINE=InnoDB");

        Exec($"CALL SchemaSmith_TableQuench('CheckGatingMaria', '{_testDb}', '[{{ \"Name\": \"`{TableName}`\", \"Engine\": \"InnoDB\", \"Columns\": [ "
             + "{ \"Name\": \"`id`\", \"DataType\": \"INT\", \"Nullable\": false }, { \"Name\": \"`floor`\", \"OldName\": \"`low`\", \"DataType\": \"INT\", \"Nullable\": true }, "
             + "{ \"Name\": \"`amount`\", \"OldName\": \"`qty`\", \"DataType\": \"INT\", \"Nullable\": true, \"CheckExpression\": \"`amount` >= `floor`\" } ], "
             + "\"Indexes\": [ { \"Name\": \"PRIMARY\", \"PrimaryKey\": true, \"Unique\": true, \"IndexColumns\": \"`id`\" } ] }]', 0, 0, 0)");

        Assert.That(() => Exec($"INSERT INTO `{_testDb}`.`{TableName}` (`id`, `floor`, `amount`) VALUES (9, 5, 1)"), Throws.Exception, "the check must still be in force");
    }

    [Test]
    public void Below10222_ATablesUndeclaredCheck_IsKept()
    {
        MakeTheTable(more: $", CONSTRAINT `CK_{TableName}_live` CHECK (`qty` >= 0)");
        SimulateBelow10222();

        DeployWithout();

        AssertNegativeQtyIsRefused();
        Assert.That(CheckAuditCount("dropped"), Is.Zero);
    }

    [Test]
    public void Below10222_AnUnchangedColumnWithItsOwnCheck_IsLeftAlone()
    {
        MakeTheTable("INT NULL CHECK (`qty` >= 0)");
        SimulateBelow10222();

        DeployWithout();

        AssertNegativeQtyIsRefused();
    }

    // A column is changed by restating it, and the statement cannot restate a check that cannot be read.
    [Test]
    public void Below10222_AChangedColumnWithItsOwnCheck_IsRefused_AndKeepsBoth()
    {
        MakeTheTable("INT NULL CHECK (`qty` >= 0)");
        SimulateBelow10222();

        Assert.That(() => DeployWithout("BIGINT"), Throws.Exception.With.Message.Contains("CHECK"));

        AssertNegativeQtyIsRefused();
        Assert.That(QtyType(), Is.EqualTo("int"));
        Assert.That(Scalar($"SELECT COUNT(*) FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID() AND Message LIKE '%{TableName}%qty%10.2.22%'"),
            Is.GreaterThanOrEqualTo(1), "the log names the column and the version that can");
    }

    [Test]
    public void Below10222_APreviewOfAChangedColumnWithItsOwnCheck_SaysItWouldBeRefused()
    {
        MakeTheTable("INT NULL CHECK (`qty` >= 0)");
        SimulateBelow10222();
        Exec("DELETE FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID()");

        DeployWithout("BIGINT", whatIf: true);

        Assert.That(Scalar($"SELECT COUNT(*) FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID() AND ActionType = 'wouldRefuse' AND ObjectType = 'table' AND ObjectName = '{TableName}'"),
            Is.EqualTo(1), "what ends the preview");
        Assert.That(Scalar($"SELECT COUNT(*) FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID() AND Message LIKE '%Would refuse%{TableName}%qty%'"),
            Is.GreaterThanOrEqualTo(1));
    }

    [Test]
    public void Below10222_AColumnWithItsOwnCheck_IsNotMovedInPlace()
    {
        Exec($"CREATE TABLE `{_testDb}`.`{TableName}` (`qty` INT NULL CHECK (`qty` >= 0), `id` INT NOT NULL, CONSTRAINT `pk_{TableName}` PRIMARY KEY (`id`)) ENGINE=InnoDB");
        SimulateBelow10222();

        Assert.That(() => DeployWithout(rebuild: "\"OnlineApply\": \"Prefer\", \"RebuildPolicy\": { \"OnOrderMismatch\": true },"), Throws.Exception.With.Message.Contains("CHECK"));

        AssertNegativeQtyIsRefused();
    }

    [Test]
    public void Below10222_ARebuildOfATableWithAnyCheck_IsRefused()
    {
        MakeTheTable(more: $", CONSTRAINT `CK_{TableName}_live` CHECK (`qty` >= 0)");
        SimulateBelow10222();

        Assert.That(() => DeployWithout("BIGINT", "\"RebuildPolicy\": { \"Mode\": \"ALWAYS\" },"), 
            Throws.Exception.With.Message.EqualTo($"Table rebuild refused for {TableName}: undeclared check constraint CK_{TableName}_live would be lost. See the deploy log."));

        AssertNegativeQtyIsRefused();
    }

    [Test]
    public void At10222_TheCheckIsCreated()
    {
        // The override steers SchemaSmith's gate, not the catalog: only a real 10.2.22 has the view the check is read from.
        if (Scalar("SELECT SchemaSmith_ServerVersionPatchNum()") < 100222)
            Assert.Ignore("Reading a CHECK back needs a real MariaDB 10.2.22 or later.");
        Exec("SET @schemasmith_version_patch_override = 100222");

        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(LiveCheckCount(), Is.EqualTo(1));
            Assert.That(CheckAuditCount("downgraded"), Is.Zero);
        });
    }
}
