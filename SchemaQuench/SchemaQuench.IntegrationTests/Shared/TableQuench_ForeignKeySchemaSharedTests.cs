// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using Schema.DataAccess;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// MY-027: a foreign key re-pointed at a same-named table in another database compared equal (the snapshot held only the
/// referenced table's name), so it kept referencing the old one at exit 0. The second database is the thing under test.
/// </summary>
public abstract class TableQuench_ForeignKeySchemaSharedTests : BaseTableQuenchTests
{
    // MA-054: widening a key pair (INT -> BIGINT on both sides) was refused, "Cannot change column ...: used in a foreign
    // key constraint", on every MariaDB version probed and on MySQL: the type change ran with the key still in place.
    [Test]
    public void AKeyPairWidenedOnBothSides_Deploys_AndTheForeignKeyIsBack()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        using var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        string Json(string type) => $$"""
            [{ "Name": "wpar_{{uid}}", "Columns": [ { "Name": "Id", "DataType": "{{type}}", "Nullable": false } ],
               "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "Id" } ] },
             { "Name": "wchd_{{uid}}", "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false }, { "Name": "ParentId", "DataType": "{{type}}", "Nullable": true } ],
               "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "Id" } ],
               "ForeignKeys": [ { "Name": "fkw_{{uid}}", "Columns": "ParentId", "RelatedTable": "wpar_{{uid}}", "RelatedColumns": "Id" } ] }]
            """;
        string Scalar(string sql)
        {
            cmd.CommandText = sql;
            return cmd.ExecuteScalar()?.ToString() ?? "";
        }
        try
        {
            RunTableQuenchProc(cmd, Json("INT"));
            RunTableQuenchProc(cmd, Json("BIGINT"));
            Assert.Multiple(() =>
            {
                Assert.That(Scalar($"SELECT GROUP_CONCAT(DATA_TYPE ORDER BY TABLE_NAME) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND ((TABLE_NAME = 'wpar_{uid}' AND COLUMN_NAME = 'Id') OR (TABLE_NAME = 'wchd_{uid}' AND COLUMN_NAME = 'ParentId'))"),
                    Is.EqualTo("bigint,bigint"), "both sides widened");
                Assert.That(Scalar($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = DATABASE() AND CONSTRAINT_NAME = 'fkw_{uid}'"),
                    Is.EqualTo("1"), "and the foreign key is back");
            });
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS `wchd_{uid}`; DROP TABLE IF EXISTS `wpar_{uid}`; DELETE FROM SchemaSmith_ProductOwnership WHERE ObjectName LIKE '%{uid}%'";
            TransientRetry.Run(() => cmd.ExecuteNonQuery());
        }
    }

    // Two products can deploy to one database at once. The second found the first one's record of a key it had off to widen
    // both columns, tried to put it back while one side was widened, and failed on a key that was not its own.
    [Test]
    public void AKeyAnotherDeployHasOffForAColumnChange_IsLeftToIt_AndThisDeployGoesOn()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        using var running = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(_connectionString);
        using var other = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(_connectionString);
        running.Open();
        running.ChangeDatabase(_mainDb);
        other.Open();
        other.ChangeDatabase(_mainDb);
        using var cmd = running.CreateCommand();
        using var otherCmd = other.CreateCommand();
        void Run(string sql)
        {
            cmd.CommandText = sql;
            TransientRetry.Run(() => cmd.ExecuteNonQuery());
        }
        long Count(string sql)
        {
            cmd.CommandText = sql;
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
        string OtherTable() => $$"""[{ "Name": "hoth_{{uid}}", "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false } ] }]""";
        long Keys() => Count($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = DATABASE() AND CONSTRAINT_NAME = 'fkh_{uid}'");
        try
        {
            Run($"CREATE TABLE `hpar_{uid}` (Id INT NOT NULL PRIMARY KEY)");
            Run($"CREATE TABLE `hchd_{uid}` (Id INT NOT NULL PRIMARY KEY, ParentId INT NULL, CONSTRAINT `fkh_{uid}` FOREIGN KEY (ParentId) REFERENCES `hpar_{uid}` (Id))");
            Run($"CALL SchemaSmith_SetAsideForeignKey('{_mainDb}', 'hchd_{uid}', 'fkh_{uid}', 'ALTER TABLE `hchd_{uid}` DROP FOREIGN KEY `fkh_{uid}`')");
            Run($"ALTER TABLE `hpar_{uid}` MODIFY Id BIGINT NOT NULL");
            Assert.That(Keys(), Is.Zero, "setup: the first deploy has the key off, with one side widened");

            Assert.DoesNotThrow(() => RunTableQuenchProc(otherCmd, OtherTable(), productName: $"Other_{uid}"));
            Assert.That(Count($"SELECT COUNT(*) FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE KeyName = 'fkh_{uid}'"), Is.EqualTo(1), "the key's record is left to the deploy that wrote it");

            Run($"ALTER TABLE `hchd_{uid}` MODIFY ParentId BIGINT NULL");
            RunTableQuenchProc(cmd, OtherTable(), productName: $"Other_{uid}");
            Assert.That(Keys(), Is.EqualTo(1), "and that deploy puts the key back");
        }
        finally
        {
            Run($"DROP TABLE IF EXISTS `hchd_{uid}`; DROP TABLE IF EXISTS `hpar_{uid}`; DROP TABLE IF EXISTS `hoth_{uid}`; " +
                $"DELETE FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE KeyName = 'fkh_{uid}'; DELETE FROM SchemaSmith_ProductOwnership WHERE ObjectName LIKE '%{uid}%'");
        }
    }

    // A key declared ON DELETE / ON UPDATE SET NULL deploys with both actions, nulls the child when its parent goes, and a
    // redeploy of the same declaration leaves it as it is.
    [Test]
    public void ASetNullForeignKey_NullsTheChild_AndARedeployLeavesTheKeyAlone()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        using var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        var json = $$"""
            [{ "Name": "snpar_{{uid}}", "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false } ],
               "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "Id" } ] },
             { "Name": "snchd_{{uid}}", "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false }, { "Name": "ParentId", "DataType": "INT", "Nullable": true } ],
               "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "Id" } ],
               "ForeignKeys": [ { "Name": "fksn_{{uid}}", "Columns": "ParentId", "RelatedTable": "snpar_{{uid}}", "RelatedColumns": "Id",
                                  "DeleteAction": "SET NULL", "UpdateAction": "SET NULL" } ] }]
            """;
        string Scalar(string sql)
        {
            cmd.CommandText = sql;
            return cmd.ExecuteScalar()?.ToString() ?? "";
        }
        try
        {
            RunTableQuenchProc(cmd, json);
            Assert.That(Scalar($"SELECT CONCAT(DELETE_RULE, '/', UPDATE_RULE) FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = DATABASE() AND CONSTRAINT_NAME = 'fksn_{uid}'"),
                Is.EqualTo("SET NULL/SET NULL"), "both actions deployed");

            cmd.CommandText = $"INSERT INTO `snpar_{uid}` VALUES (1); INSERT INTO `snchd_{uid}` VALUES (10, 1); DELETE FROM `snpar_{uid}` WHERE Id = 1";
            cmd.ExecuteNonQuery();
            Assert.That(Scalar($"SELECT COALESCE(ParentId, 'null') FROM `snchd_{uid}` WHERE Id = 10"), Is.EqualTo("null"), "deleting the parent nulls the child");

            cmd.CommandText = "DELETE FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID()";
            cmd.ExecuteNonQuery();
            RunTableQuenchProc(cmd, json);
            Assert.That(Scalar($"SELECT COUNT(*) FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID() AND ObjectName LIKE '%fksn_{uid}%'"),
                Is.EqualTo("0"), "a redeploy of the same key changes nothing");
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS `snchd_{uid}`; DROP TABLE IF EXISTS `snpar_{uid}`; DELETE FROM SchemaSmith_ProductOwnership WHERE ObjectName LIKE '%{uid}%'";
            TransientRetry.Run(() => cmd.ExecuteNonQuery());
        }
    }

    // MA-055 (MDEV-35630): MariaDB 10.4 to 11.4.12 refused to widen a column that follows a STORED generated column
    // while the table had a foreign key on any column, naming that unrelated key (1832). The floor sweep's 10.6 band runs it.
    [Test]
    public void AColumnAfterAStoredGeneratedColumnWidened_OnATableWithAnUnrelatedForeignKey_Deploys_AndTheKeyIsBack()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        using var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        string Json(int width) => $$"""
            [{ "Name": "gpar_{{uid}}", "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false } ],
               "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "Id" } ] },
             { "Name": "gchd_{{uid}}", "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false },
                 { "Name": "Flag", "DataType": "INT", "Nullable": true },
                 { "Name": "Twice", "DataType": "INT", "Nullable": true, "GenerationExpression": "`Flag` * 2", "Generated": "STORED" },
                 { "Name": "ParentId", "DataType": "INT", "Nullable": true },
                 { "Name": "Label", "DataType": "VARCHAR({{width}})", "Nullable": true } ],
               "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "Id" } ],
               "ForeignKeys": [ { "Name": "fkg_{{uid}}", "Columns": "ParentId", "RelatedTable": "gpar_{{uid}}", "RelatedColumns": "Id" } ] }]
            """;
        string Scalar(string sql)
        {
            cmd.CommandText = sql;
            return cmd.ExecuteScalar()?.ToString() ?? "";
        }
        try
        {
            // Built by hand: a deploy creates generated columns last, so only a table it did not create has one mid-row.
            cmd.CommandText = $"""
                CREATE TABLE gpar_{uid} (Id INT NOT NULL PRIMARY KEY);
                CREATE TABLE gchd_{uid} (Id INT NOT NULL PRIMARY KEY, Flag INT NULL, Twice INT AS (Flag * 2) STORED,
                  ParentId INT NULL, Label VARCHAR(10) NULL, KEY fkg_{uid} (ParentId),
                  CONSTRAINT fkg_{uid} FOREIGN KEY (ParentId) REFERENCES gpar_{uid} (Id))
                """;
            cmd.ExecuteNonQuery();
            RunTableQuenchProc(cmd, Json(25));
            Assert.Multiple(() =>
            {
                Assert.That(Scalar($"SELECT COLUMN_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'gchd_{uid}' AND COLUMN_NAME = 'Label'"),
                    Is.EqualTo("varchar(25)"), "widened");
                Assert.That(Scalar($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = DATABASE() AND CONSTRAINT_NAME = 'fkg_{uid}'"),
                    Is.EqualTo("1"), "and the foreign key is back");
            });
        }
        finally
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS `gchd_{uid}`; DROP TABLE IF EXISTS `gpar_{uid}`; DELETE FROM SchemaSmith_ProductOwnership WHERE ObjectName LIKE '%{uid}%'";
            TransientRetry.Run(() => cmd.ExecuteNonQuery());
        }
    }

    [Test]
    public void AForeignKeyMovedToAnotherDatabasesTable_ReferencesTheDeclaredOne()
    {
        var uid = Guid.NewGuid().ToString("N")[..8];
        var other = $"fkother_{uid}";
        var child = $"fkchild_{uid}";
        using var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(_connectionString);
        conn.Open();
        conn.ChangeDatabase(_mainDb);
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 300;
        void Exec(string sql)
        {
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
        string Json(string schema) => $$"""
            [{ "Name": "{{child}}",
               "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false }, { "Name": "ParentId", "DataType": "INT", "Nullable": true } ],
               "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "Id" } ],
               "ForeignKeys": [ { "Name": "fk_{{uid}}", "Columns": "ParentId", {{schema}}"RelatedTable": "fkparent_{{uid}}", "RelatedColumns": "Id" } ] }]
            """;
        string Referenced()
        {
            cmd.CommandText = $"SELECT CONCAT(UNIQUE_CONSTRAINT_SCHEMA, '.', REFERENCED_TABLE_NAME) FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = DATABASE() AND CONSTRAINT_NAME = 'fk_{uid}'";
            return cmd.ExecuteScalar()?.ToString() ?? "";
        }
        try
        {
            Exec($"CREATE DATABASE `{other}`; CREATE TABLE `{other}`.`fkparent_{uid}` (Id INT NOT NULL PRIMARY KEY); CREATE TABLE `{_mainDb}`.`fkparent_{uid}` (Id INT NOT NULL PRIMARY KEY)");
            RunTableQuenchProc(cmd, Json(""));
            Assert.That(Referenced(), Is.EqualTo($"{_mainDb}.fkparent_{uid}").IgnoreCase, "precondition: its own database");

            RunTableQuenchProc(cmd, Json($"\"RelatedTableSchema\": \"{other}\", "));
            Assert.That(Referenced(), Is.EqualTo($"{other}.fkparent_{uid}").IgnoreCase, "re-pointed at the other database's table");

            Exec("DELETE FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID()");
            RunTableQuenchProc(cmd, Json($"\"RelatedTableSchema\": \"{other}\", "));
            cmd.CommandText = $"SELECT COALESCE(GROUP_CONCAT(CONCAT(ObjectType, ' ', ObjectName, ' ', ActionType) SEPARATOR '; '), '') FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID() AND ObjectName LIKE '%fk_{uid}%'";
            var audit = cmd.ExecuteScalar()?.ToString();
            cmd.CommandText = $"SELECT COALESCE(GROUP_CONCAT(CONCAT(ObjectType, ' ', ObjectName, ' ', ActionType) SEPARATOR '; '), '') FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID()";
            var allAudit = cmd.ExecuteScalar()?.ToString();
            cmd.CommandText = $"SELECT COALESCE(GROUP_CONCAT(Message SEPARATOR ' | '), '') FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID() AND Message LIKE '%{uid}%'";
            Assert.That(audit, Is.Empty, $"then a redeploy is a no-op; its audit: {allAudit}; messages naming {uid}: {cmd.ExecuteScalar()}");
        }
        finally
        {
            TransientRetry.Run(() => Exec($"DROP TABLE IF EXISTS `{_mainDb}`.`{child}`; DROP TABLE IF EXISTS `{_mainDb}`.`fkparent_{uid}`; DROP DATABASE IF EXISTS `{other}`; DELETE FROM SchemaSmith_ProductOwnership WHERE ObjectName LIKE '%{uid}%'"));
        }
    }
}
