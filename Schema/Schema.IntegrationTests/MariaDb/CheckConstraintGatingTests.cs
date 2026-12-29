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

        DeployWithout("BIGINT", whatIf: true);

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
