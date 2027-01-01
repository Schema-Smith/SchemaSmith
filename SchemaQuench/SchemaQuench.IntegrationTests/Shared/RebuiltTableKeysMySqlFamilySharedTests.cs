// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>The MySQL family's part of <see cref="RebuiltTableKeysSharedTests"/>, where a foreign key holds rows it was never checked against.</summary>
public abstract class RebuiltTableKeysMySqlFamilySharedTests : RebuiltTableKeysSharedTests
{
    protected override string ProductName => "RebuiltTableKeysProduct";
    protected override string SchemaJson => "";
    protected override string RelatedSchemaJson => "";
    protected override string Int => "int";
    protected override string CaseSensitive => """{ "Name": "code", "DataType": "varchar(20)", "Nullable": false, "CharacterSet": "utf8mb4", "Collation": "utf8mb4_bin" }""";
    protected override string CaseInsensitive => """{ "Name": "code", "DataType": "varchar(20)", "Nullable": false, "CharacterSet": "utf8mb4", "Collation": "utf8mb4_general_ci" }""";
    protected override string DropTables => $"DROP TABLE IF EXISTS {Table}; DROP TABLE IF EXISTS {Parent}; DROP TABLE IF EXISTS {Accepted}";
    protected override string InThisDatabase => " AND TABLE_SCHEMA = DATABASE()";
    protected override string PrimaryKeyName(string table) => "PRIMARY";
    /// <summary>A text for each check of the table: its name, its expression and whether it is enforced.</summary>
    protected abstract string Checks { get; }
    protected Version Server => Version.Parse(Scalar("SELECT SUBSTRING_INDEX(VERSION(), '-', 1)")!.ToString()!);

    protected override string TryEach(params (string Label, string Insert)[] rows) =>
        $"CREATE TABLE IF NOT EXISTS {Accepted} (label VARCHAR(60));\nDROP PROCEDURE IF EXISTS rbk_try;\nDELIMITER $$\nCREATE PROCEDURE rbk_try()\nBEGIN\n" +
        string.Join("\n", rows.Select(r => $"BEGIN DECLARE EXIT HANDLER FOR SQLEXCEPTION BEGIN END; {r.Insert}; INSERT INTO {Accepted} VALUES ('{r.Label}'); END;")) +
        "\nEND$$\nDELIMITER ;\nCALL rbk_try();\nDROP PROCEDURE rbk_try;";

    protected override string Rules() => string.Join(" | ",
        Scalar($"""
            SELECT GROUP_CONCAT(k.rule_text ORDER BY k.rule_text SEPARATOR '; ')
              FROM (SELECT CONCAT(INDEX_NAME, '(', GROUP_CONCAT(COALESCE(COLUMN_NAME, 'expression'), IF(SUB_PART IS NULL, '', CONCAT('(', SUB_PART, ')')), IF(COLLATION = 'D', ' DESC', '') ORDER BY SEQ_IN_INDEX), ')', NON_UNIQUE, INDEX_TYPE, INDEX_COMMENT) AS rule_text
                      FROM INFORMATION_SCHEMA.STATISTICS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{Table}' GROUP BY INDEX_NAME, NON_UNIQUE, INDEX_TYPE, INDEX_COMMENT) k
            """),
        Scalar($"""
            SELECT GROUP_CONCAT(CONCAT(k.CONSTRAINT_NAME, ' ', k.COLUMN_NAME, '>', k.REFERENCED_TABLE_NAME, '.', k.REFERENCED_COLUMN_NAME, ' ', r.DELETE_RULE, ' ', r.UPDATE_RULE) ORDER BY k.CONSTRAINT_NAME SEPARATOR '; ')
              FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE k
              JOIN INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS r ON r.CONSTRAINT_SCHEMA = k.CONSTRAINT_SCHEMA AND r.TABLE_NAME = k.TABLE_NAME AND r.CONSTRAINT_NAME = k.CONSTRAINT_NAME
             WHERE k.TABLE_SCHEMA = DATABASE() AND k.TABLE_NAME = '{Table}' AND k.REFERENCED_TABLE_NAME IS NOT NULL
            """),
        HasChecks ? Scalar(Checks) : "");

    // The engine never checks the rows that are there when foreign_key_checks is off, and the key stays on the table.
    [Test]
    public void RowsThatAlreadyBreakAForeignKey_StayUnderIt()
    {
        FirstDeploy();
        Exec($"SET foreign_key_checks = 0; UPDATE {Table} SET self_id = 2, parent_id = 77 WHERE id = 1; SET foreign_key_checks = 1");
        var before = Rules();
        WriteFile("Between", "rows.sql", TryEach(("foreign key", Insert(15, "'t'", "95", parent: "99"))));
        Declare("bigint");

        var deploy = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(deploy.DescribeAudit(), Does.Contain("rebuilt"));
            Assert.That(WentIn(), Is.Empty);
            Assert.That(Rules(), Is.EqualTo(before));
            Assert.That(Count($"SELECT COUNT(*) FROM {Table} WHERE id = 1 AND self_id = 2 AND parent_id = 77"), Is.EqualTo(1));
        });
    }

    // A deploy killed between the swap and the last step leaves the keys under the names they had on the working copy.
    [Test]
    public void KeysLeftUnderTheirWorkingNames_HaveTheirOwnAfterTheNextDeploy()
    {
        FirstDeploy();
        var before = Rules();
        var dropCheck = Platform == Schema.Domain.Platform.MySQL ? "DROP CHECK" : "DROP CONSTRAINT";
        Exec($"ALTER TABLE {Table} DROP FOREIGN KEY fk_rbk_parent, DROP FOREIGN KEY fk_rbk_self, ADD CONSTRAINT ss_0a1b2c3d4e5f_f4 FOREIGN KEY (parent_id) REFERENCES {Parent} (id), ADD CONSTRAINT ss_0a1b2c3d4e5f_f5 FOREIGN KEY (self_id) REFERENCES {Table} (id)" +
             (HasChecks ? $"; ALTER TABLE {Table} {dropCheck} ck_rbk_qty, ADD CONSTRAINT ss_0a1b2c3d4e5f_c1 CHECK (qty > 0)" : ""));

        var deploy = Deploy();

        Assert.That(Rules(), Is.EqualTo(before), deploy.DescribeAudit());
    }

    // The engine wants a key for an AUTO_INCREMENT column when the table is created, so this one is there before the others.
    [Test]
    public void TheKeyOfAnAutoIncrementColumn_IsThereOnce()
    {
        const string indexes = """{ "Name": "ux_rbk_seq", "Unique": true, "IndexColumns": "seq" }, { "Name": "ux_rbk_code", "Unique": true, "IndexColumns": "code(5),qty", "Description": "it's `one`" }""";
        MoreColumns = """{ "Name": "seq", "DataType": "int", "Nullable": false, "AutoIncrement": true },""";
        WritePackage("""{ "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""", "Between");
        WriteFile("Tables", "parent.json", $$"""{ "Name": "{{Parent}}", "Columns": [ { "Name": "id", "DataType": "int", "Nullable": false } ], "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }""");
        Declare(Int, indexes);
        Deploy();
        Exec($"INSERT INTO {Parent} (id) VALUES (1)");
        Exec(Insert(1, "'abcdef'", "1"));
        var before = Rules();
        WriteFile("Between", "rows.sql", TryEach(("prefix key", Insert(11, "'abcdeX'", "91"))));
        Declare("bigint", indexes);

        var deploy = Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(deploy.DescribeAudit(), Does.Contain("rebuilt"));
            Assert.That(WentIn(), Is.Empty);
            Assert.That(Rules(), Is.EqualTo(before));
        });
    }
}
