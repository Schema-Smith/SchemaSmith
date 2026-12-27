// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using Schema.DataAccess;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

public abstract class TableQuench_DropCheckConstraintsSharedTests : BaseTableQuenchTests
{
    // Non-vacuous + the ### Fixed: MySQL previously dropped a table-level CHECK only as a side
    // effect of a column drop, never by absence (only PostgreSQL did). Now it does by default.
    // ChkControl's check is removed from the JSON with no flag -> dropped (the normalization);
    // ChkSuppressed sets DropCheckConstraintsRemovedFromProduct:false -> its check survives.
    [Test]
    public void TableQuench_ShouldSuppressCheckDropWhenTableFlagIsFalse()
    {
        if (!TargetSupportsCheckConstraints())
            Assert.Ignore("CHECK constraints require MySQL 8.0.16; skipped below the floor.");
        using var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        cmd.CommandText = $"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = '{_mainDb}' AND CONSTRAINT_NAME = 'CK_ChkMyChkSuppressed' AND CONSTRAINT_TYPE = 'CHECK'";
        Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(1), "CK_ChkMyChkSuppressed should still exist (suppressed by table flag).");

        cmd.CommandText = $"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = '{_mainDb}' AND CONSTRAINT_NAME = 'CK_ChkMyChkControl' AND CONSTRAINT_TYPE = 'CHECK'";
        Assert.That(Convert.ToInt32(cmd.ExecuteScalar()), Is.EqualTo(0), "CK_ChkMyChkControl should be gone (dropped by absence, the normalization).");

        conn.Close();
    }

    // A column that goes takes its checks along, so the search for them has to find that column's and no other's: "_" stood for
    // any character, and a column with a backtick in its name was not found, so the drop of the column was refused.
    [TestCase("a_b", "axb")]
    [TestCase("c`d", "c_d")]
    public void ADroppedColumn_TakesItsOwnChecks_AndNoOtherColumns(string dropped, string kept)
    {
        if (!TargetSupportsCheckConstraints())
            Assert.Ignore("CHECK constraints require MySQL 8.0.16; skipped below the floor.");
        using var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        var table = $"ChkMyChkColumn{(int)dropped[1]}";
        static string Quoted(string name) => $"`{name.Replace("`", "``")}`";
        cmd.CommandText = $"""
            CREATE TABLE `{_mainDb}`.`{table}` (`Id` INT NOT NULL, {Quoted(dropped)} INT, {Quoted(kept)} INT, `other` INT,
              CONSTRAINT `CK_{table}_kept` CHECK ({Quoted(kept)} > `Id`), CONSTRAINT `CK_{table}_dropped` CHECK ({Quoted(dropped)} > `Id`));
            """;
        cmd.ExecuteNonQuery();

        RunTableQuenchProc(cmd, $$"""
            [ { "Name": "{{table}}", "DropCheckConstraintsRemovedFromProduct": false,
                "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false }, { "Name": "{{kept}}", "DataType": "INT", "Nullable": true }, { "Name": "other", "DataType": "INT", "Nullable": true } ] } ]
            """);

        cmd.CommandText = $"SELECT GROUP_CONCAT(CONSTRAINT_NAME) FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = '{_mainDb}' AND TABLE_NAME = '{table}' AND CONSTRAINT_TYPE = 'CHECK'";
        Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo($"CK_{table}_kept"));
        cmd.CommandText = $"SELECT GROUP_CONCAT(COLUMN_NAME ORDER BY ORDINAL_POSITION) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = '{_mainDb}' AND TABLE_NAME = '{table}'";
        Assert.That(cmd.ExecuteScalar()?.ToString(), Is.EqualTo($"Id,{kept},other"));
    }

    [OneTimeSetUp]
    public void Setup()
    {
        using var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();

        // Multi-column checks so the names don't collide with the CK_<table>_<column> column-check
        // convention. Created directly so they exist before the quench removes them by absence.
        cmd.CommandText = $@"
CREATE TABLE `{_mainDb}`.`ChkMyChkSuppressed` (`Id` INT NOT NULL, `Val` INT, CONSTRAINT `CK_ChkMyChkSuppressed` CHECK (`Val` > `Id`));
CREATE TABLE `{_mainDb}`.`ChkMyChkControl` (`Id` INT NOT NULL, `Val` INT, CONSTRAINT `CK_ChkMyChkControl` CHECK (`Val` > `Id`));";
        cmd.ExecuteNonQuery();

        var json = """
            [
            {
                "Name": "ChkMyChkSuppressed",
                "DropCheckConstraintsRemovedFromProduct": false,
                "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false }, { "Name": "Val", "DataType": "INT", "Nullable": true } ]
            },
            {
                "Name": "ChkMyChkControl",
                "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false }, { "Name": "Val", "DataType": "INT", "Nullable": true } ]
            }
            ]
            """;
        RunTableQuenchProc(cmd, json);

        conn.Close();
    }
}
