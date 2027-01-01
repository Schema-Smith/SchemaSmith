// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

#nullable enable
using System;
using System.Data;
using MySqlConnector;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

// A table rebuild drops every foreign key that references the table, because MySQL moves an inbound key to follow
// the table renamed aside. Only keys this package declares came back, so a key another product holds, or one a DBA
// added, was gone for good. A rebuild now sets every inbound key aside and the foreign-key pass restores it as it was.
public abstract class RebuildTablePreservationSharedTests : BaseTableQuenchTests
{
    private sealed class Run : IDisposable
    {
        public readonly IDbConnection Conn;
        public readonly string Uid = Guid.NewGuid().ToString("N")[..8];
        public readonly string Db;
        public string Parent => $"rbp_{Uid}";
        public string Child => $"rbc_{Uid}";
        public string Other => $"rbo_{Uid}";
        // MySQL names a foreign key once per database, and these fixtures run side by side in one.
        public string ChildKey => $"fk_child_{Uid}";
        public string OtherDb => $"rbx_{Uid}";

        public Run(Platform platform, string connectionString, string db)
        {
            Db = db;
            Conn = DbConnectionFactory.ForPlatform(platform).GetDbConnection(connectionString);
            Conn.Open();
            Exec($"USE `{Db}`");
        }

        public void Exec(string sql)
        {
            using var cmd = Conn.CreateCommand();
            cmd.CommandTimeout = 300;
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        public string? Scalar(string sql)
        {
            using var cmd = Conn.CreateCommand();
            cmd.CommandTimeout = 300;
            cmd.CommandText = sql;
            var v = cmd.ExecuteScalar();
            return v == null || v == DBNull.Value ? null : v.ToString();
        }

        public string Json(string valType, string idType = "INT", bool child = false, string? childKey = null,
                           bool primaryKey = true, bool uniqueCode = false)
        {
            var indexes = (primaryKey ? """{ "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "Id" }""" : "")
                          + (primaryKey && uniqueCode ? ", " : "")
                          + (uniqueCode ? """{ "Name": "uq_code", "Unique": true, "IndexColumns": "Code" }""" : "");
            return $$"""
[ { "Name": "{{Parent}}", "RebuildPolicy": { "Mode": "ALWAYS" },
    "Columns": [ { "Name": "Id", "DataType": "{{idType}}", "Nullable": false }, { "Name": "Code", "DataType": "VARCHAR(20)", "Nullable": true },
                 { "Name": "Val", "DataType": "{{valType}}", "Nullable": true } ],
    "Indexes": [ {{indexes}} ] }
""" + (child ? $$"""
, { "Name": "{{Child}}",
    "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false }, { "Name": "ParentId", "DataType": "INT", "Nullable": true } ],
    "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "Id" } ],
    "ForeignKeys": [ { "Name": "{{childKey ?? ChildKey}}", "Columns": "ParentId", "RelatedTable": "{{Parent}}", "RelatedColumns": "Id" } ] }
""" : "") + "]";
        }

        // The key's delete rule when it is on its table and references the live parent; null when it is not.
        public string? Key(string table, string name, string? db = null) => Scalar(
            "SELECT DELETE_RULE FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS " +
            $"WHERE CONSTRAINT_SCHEMA = '{db ?? Db}' AND TABLE_NAME = '{table}' AND CONSTRAINT_NAME = '{name}' " +
            $"AND UNIQUE_CONSTRAINT_SCHEMA = '{Db}' AND REFERENCED_TABLE_NAME = '{Parent}'");

        public string SetAside(string table) => Scalar(
            $"SELECT COUNT(*) FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE ChildTable = '{table}'") ?? "";

        public string? CreateTime() => Scalar(
            $"SELECT CREATE_TIME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = '{Db}' AND TABLE_NAME = '{Parent}'");

        public string Log() => Scalar("SELECT GROUP_CONCAT(Message SEPARATOR ' | ') FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()") ?? "";

        // What a failed check needs to say why: what the deploy did, what is still set aside, and where this run's keys are.
        public string Why() =>
            Environment.NewLine + "  deploy log: " + Log()
            + Environment.NewLine + "  audit: " + (Scalar("SELECT GROUP_CONCAT(CONCAT_WS('/', ObjectType, ObjectName, ActionType) SEPARATOR '; ') FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID()") ?? "none")
            + Environment.NewLine + "  set aside: " + (Scalar("SELECT GROUP_CONCAT(CONCAT_WS('/', ChildSchema, ChildTable, KeyName, ParentTable) SEPARATOR '; ') FROM SchemaSmith_RebuildSetAsideForeignKeys") ?? "none")
            + Environment.NewLine + "  this run's keys: " + (Scalar("SELECT GROUP_CONCAT(CONCAT_WS('/', CONSTRAINT_SCHEMA, TABLE_NAME, CONSTRAINT_NAME, REFERENCED_TABLE_NAME) SEPARATOR '; ') "
                                                + $"FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS WHERE CONSTRAINT_NAME LIKE '%{Uid}%'") ?? "none");

        public void Dispose()
        {
            Exec($"DROP DATABASE IF EXISTS `{OtherDb}`");
            Exec($"DROP TABLE IF EXISTS `{Other}`, `{Child}`, `unrel_{Uid}`");
            Exec($"DROP TABLE IF EXISTS `{Parent}`, `{Parent}_SchemaSmithRebuild`, `{Parent}_SchemaSmithOld`");
            Exec($"DELETE FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE ChildTable IN ('{Other}', '{Child}', '{Parent}') OR KeyName LIKE '%{Uid}%'");
            Conn.Dispose();
        }
    }

    private void Deploy(Run r, string json, string productName = "", bool dropUnknownIndexes = false)
        => RunTableQuenchProc(r.Conn.CreateCommand(), json, productName: productName, dropUnknownIndexes: dropUnknownIndexes);

    private Run Seeded(bool uniqueCode = false)
    {
        var r = new Run(Platform, _connectionString, _mainDb);
        Deploy(r, r.Json("VARCHAR(50)", uniqueCode: uniqueCode));
        r.Exec($"INSERT INTO `{r.Parent}` (`Id`, `Code`, `Val`) VALUES (1, 'a', 'a'), (2, 'b', 'b')");
        r.Exec("SET SESSION group_concat_max_len = 1000000");
        return r;
    }

    // CREATE_TIME has one-second resolution, so a rebuild in the same second as the seed would not show.
    private static void NextSecond() => System.Threading.Thread.Sleep(1100);

    [Test]
    public void AKeyTheProductDoesNotDeclare_SurvivesARebuildOfTheTableItReferences()
    {
        using var r = Seeded();
        r.Exec($@"CREATE TABLE `{r.Other}` (`Id` INT NOT NULL PRIMARY KEY, `ParentId` INT NULL,
                    CONSTRAINT `fk_other_{r.Uid}` FOREIGN KEY (`ParentId`) REFERENCES `{r.Parent}` (`Id`) ON DELETE CASCADE);
                  INSERT INTO `{r.Other}` VALUES (10, 1);");
        var before = r.CreateTime();
        NextSecond();

        Deploy(r, r.Json("VARCHAR(60)"));

        Assert.Multiple(() =>
        {
            Assert.That(r.CreateTime(), Is.Not.EqualTo(before), "setup: the table was rebuilt");
            Assert.That(r.Key(r.Other, $"fk_other_{r.Uid}"), Is.EqualTo("CASCADE"), "the key is back, on the new table, with its actions");
            Assert.That(() => r.Exec($"INSERT INTO `{r.Other}` VALUES (11, 99)"),
                Throws.InstanceOf<MySqlException>().With.Property("Number").EqualTo(1452), "and enforcing");
            Assert.That(r.SetAside(r.Other), Is.EqualTo("0"));
        });
    }

    [Test]
    public void AKeyFromAnotherDatabase_SurvivesARebuildOfTheTableItReferences()
    {
        using var r = Seeded();
        r.Exec($@"CREATE DATABASE `{r.OtherDb}`;
                  CREATE TABLE `{r.OtherDb}`.`c` (`Id` INT NOT NULL PRIMARY KEY, `ParentId` INT NULL,
                    CONSTRAINT `fk_xdb_{r.Uid}` FOREIGN KEY (`ParentId`) REFERENCES `{r.Db}`.`{r.Parent}` (`Id`));");

        Deploy(r, r.Json("VARCHAR(60)"));

        Assert.That(r.Key("c", $"fk_xdb_{r.Uid}", r.OtherDb), Is.Not.Null, r.Why());
    }

    [Test]
    public void AKeyCreatedOverOrphanRows_ComesBackAsItWas()
    {
        using var r = Seeded();
        r.Exec($@"CREATE TABLE `{r.Other}` (`Id` INT NOT NULL PRIMARY KEY, `ParentId` INT NULL);
                  INSERT INTO `{r.Other}` VALUES (10, 99);
                  SET foreign_key_checks = 0;
                  ALTER TABLE `{r.Other}` ADD CONSTRAINT `fk_orphan_{r.Uid}` FOREIGN KEY (`ParentId`) REFERENCES `{r.Parent}` (`Id`);
                  SET foreign_key_checks = 1;");

        Assert.DoesNotThrow(() => Deploy(r, r.Json("VARCHAR(60)")), "re-added with checks on, it failed on the orphan row");
        Assert.That(r.Key(r.Other, $"fk_orphan_{r.Uid}"), Is.Not.Null, r.Why());
    }

    [Test]
    public void AnUndeclaredKeyOverAColumnThatChangesType_RefusesTheRebuildByName_BeforeAnythingChanges()
    {
        using var r = Seeded();
        r.Exec($@"CREATE TABLE `{r.Other}` (`Id` INT NOT NULL PRIMARY KEY, `ParentId` INT NULL,
                    CONSTRAINT `fk_other_{r.Uid}` FOREIGN KEY (`ParentId`) REFERENCES `{r.Parent}` (`Id`));");
        var before = r.CreateTime();
        NextSecond();

        var ex = Assert.Catch(() => Deploy(r, r.Json("VARCHAR(60)", idType: "BIGINT")));

        Assert.Multiple(() =>
        {
            Assert.That(ex!.Message, Does.Contain($"fk_other_{r.Uid}"));
            Assert.That(r.Log(), Does.Contain($"fk_other_{r.Uid}").And.Contain("the referenced columns to keep their current definition"));
            Assert.That(r.CreateTime(), Is.EqualTo(before), "the table was not rebuilt");
            Assert.That(r.Key(r.Other, $"fk_other_{r.Uid}"), Is.Not.Null, "and the key is where it was" + r.Why());
        });
    }

    // With DropUnknownIndexes on the deploy would drop the undeclared unique key anyway, so it is the inbound key that
    // cannot be restored; with it off, the rebuild is refused for the key itself first (the test after this one).
    [Test]
    public void AnUndeclaredKeyWithNoDeclaredKeyToReference_RefusesTheRebuildByName()
    {
        using var r = Seeded();
        r.Exec($@"ALTER TABLE `{r.Parent}` ADD UNIQUE KEY `uq_dba` (`Code`);
                  CREATE TABLE `{r.Other}` (`Id` INT NOT NULL PRIMARY KEY, `Code` VARCHAR(20) NULL,
                    CONSTRAINT `fk_code_{r.Uid}` FOREIGN KEY (`Code`) REFERENCES `{r.Parent}` (`Code`));");

        var ex = Assert.Catch(() => Deploy(r, r.Json("VARCHAR(60)"), dropUnknownIndexes: true));

        Assert.Multiple(() =>
        {
            Assert.That(ex!.Message, Does.Contain($"fk_code_{r.Uid}"));
            Assert.That(r.Log(), Does.Contain("a declared primary key or unique index over exactly (`Code`)"));
            Assert.That(r.Key(r.Other, $"fk_code_{r.Uid}"), Is.Not.Null, r.Why());
        });
    }

    // Paul, 2026-11-10: a rebuild never loses an index the deploy keeps. The shadow has the declared indexes only, so one
    // the package does not declare is refused by name, with DropUnknownIndexes off, before anything changes.
    [Test]
    public void AnIndexThePackageDoesNotDeclare_RefusesTheRebuildByName()
    {
        using var r = Seeded();
        r.Exec($"CREATE INDEX `ix_dba_{r.Uid}` ON `{r.Parent}` (`Code`)");
        var before = r.CreateTime();
        NextSecond();

        var ex = Assert.Catch(() => Deploy(r, r.Json("VARCHAR(60)")));

        Assert.Multiple(() =>
        {
            Assert.That(ex!.Message, Does.Contain($"ix_dba_{r.Uid}"), r.Why());
            Assert.That(r.CreateTime(), Is.EqualTo(before), "the table was not rebuilt");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.STATISTICS WHERE TABLE_SCHEMA = '{r.Db}' AND TABLE_NAME = '{r.Parent}' AND INDEX_NAME = 'ix_dba_{r.Uid}'"),
                Is.EqualTo("1"), "and the index is still there");
        });
    }

    // No setting drops an undeclared primary key, so DropUnknownIndexes does not let the rebuild lose it either.
    [Test]
    public void APrimaryKeyThePackageDoesNotDeclare_RefusesTheRebuild_AndStaysInForce([Values] bool dropUnknownIndexes)
    {
        using var r = Seeded();
        var before = r.CreateTime();
        NextSecond();

        var ex = Assert.Catch(() => Deploy(r, r.Json("VARCHAR(60)", primaryKey: false, uniqueCode: true), dropUnknownIndexes: dropUnknownIndexes));

        Assert.Multiple(() =>
        {
            Assert.That(ex!.Message, Does.Contain(r.Parent).And.Contain("primary key"), r.Why());
            Assert.That(r.CreateTime(), Is.EqualTo(before), "the table was not rebuilt");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.STATISTICS WHERE TABLE_SCHEMA = '{r.Db}' AND TABLE_NAME = '{r.Parent}' AND INDEX_NAME = 'PRIMARY'"), Is.EqualTo("1"), "the key is still there");
        });
    }

    // The same rule for a check or a foreign key: a drop setting off, for the run or for the table, keeps it, and the rebuild
    // took it without a word.
    // The run-wide check setting is a parameter of the procedure, which the shared helper leaves on.
    [TestCase("check constraint", true)]
    [TestCase("foreign key", true)]
    [TestCase("foreign key", false)]
    public void AnObjectThePackageDoesNotDeclareAndTheDeployKeeps_RefusesTheRebuildByName(string kind, bool keptByTheTable)
    {
        using var r = Seeded();
        var check = kind == "check constraint";
        if (check && r.Scalar("SELECT SchemaSmith_SupportsCheckConstraints()") != "1") Assert.Ignore("this version has no check constraints to read");
        var setting = check ? "DropCheckConstraintsRemovedFromProduct" : "DropForeignKeysRemovedFromProduct";
        r.Exec(check ? $"ALTER TABLE `{r.Parent}` ADD CONSTRAINT `kept_{r.Uid}` CHECK (`Id` > 0)"
                     : $"CREATE TABLE `{r.Other}` (`Id` INT NOT NULL PRIMARY KEY); INSERT INTO `{r.Other}` VALUES (1), (2); " +
                       $"ALTER TABLE `{r.Parent}` ADD CONSTRAINT `kept_{r.Uid}` FOREIGN KEY (`Id`) REFERENCES `{r.Other}` (`Id`)");
        string? Count() => r.Scalar($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS WHERE TABLE_SCHEMA = '{r.Db}' AND TABLE_NAME = '{r.Parent}' AND CONSTRAINT_NAME = 'kept_{r.Uid}'");
        Assert.That(Count(), Is.EqualTo("1"), "setup");
        var json = r.Json("VARCHAR(60)");
        var kept = json.Replace($"\"Name\": \"{r.Parent}\",", $"\"Name\": \"{r.Parent}\", \"{setting}\": false,");
        Assert.That(kept, Is.Not.EqualTo(json), "setup");
        var before = r.CreateTime();
        NextSecond();

        if (!keptByTheTable) r.Exec("SET @ss_drop_foreign_keys_removed = 0");
        var ex = Assert.Catch(() => Deploy(r, keptByTheTable ? kept : json));
        Assert.Multiple(() =>
        {
            Assert.That(ex!.Message, Does.Contain($"{kind} kept_{r.Uid}"), r.Why());
            Assert.That(r.Log(), Does.Contain(setting));
            Assert.That(r.CreateTime(), Is.EqualTo(before), "the table was not rebuilt");
            Assert.That(Count(), Is.EqualTo("1"), "and the object is still there");
        });

        r.Exec("SET @ss_drop_foreign_keys_removed = 1");
        Deploy(r, json);
        Assert.Multiple(() =>
        {
            Assert.That(r.CreateTime(), Is.Not.EqualTo(before), "with the setting on the rebuild runs");
            Assert.That(Count(), Is.EqualTo("0"), "and the object is dropped, as it is in place");
        });
    }

    // With DropUnknownIndexes on the deploy drops an unknown index anyway, so there is nothing for the rebuild to lose.
    [Test]
    public void AnIndexThePackageDoesNotDeclare_WithDropUnknownIndexes_DoesNotStopTheRebuild()
    {
        using var r = Seeded();
        r.Exec($"CREATE INDEX `ix_dba_{r.Uid}` ON `{r.Parent}` (`Code`)");
        var before = r.CreateTime();
        NextSecond();

        Assert.DoesNotThrow(() => Deploy(r, r.Json("VARCHAR(60)"), dropUnknownIndexes: true));

        Assert.That(r.CreateTime(), Is.Not.EqualTo(before), "the table was rebuilt");
    }

    [Test]
    public void AnUndeclaredKeyOverAColumnTheRebuildDrops_RefusesTheRebuildByName()
    {
        using var r = Seeded(uniqueCode: true);
        r.Exec($@"CREATE TABLE `{r.Other}` (`Id` INT NOT NULL PRIMARY KEY, `Code` VARCHAR(20) NULL,
                    CONSTRAINT `fk_code_{r.Uid}` FOREIGN KEY (`Code`) REFERENCES `{r.Parent}` (`Code`));");
        var withoutCode = $$"""
[ { "Name": "{{r.Parent}}", "RebuildPolicy": { "Mode": "ALWAYS" },
    "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false }, { "Name": "Val", "DataType": "VARCHAR(60)", "Nullable": true } ],
    "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "Id" } ] } ]
""";

        var ex = Assert.Catch(() => Deploy(r, withoutCode));

        Assert.Multiple(() =>
        {
            Assert.That(ex!.Message, Does.Contain($"fk_code_{r.Uid}"));
            Assert.That(r.Log(), Does.Contain("every referenced column to stay declared"));
            Assert.That(r.Key(r.Other, $"fk_code_{r.Uid}"), Is.Not.Null, r.Why());
        });
    }

    // A declared table's undeclared key is dropped, as on every engine, unless the table sets
    // DropForeignKeysRemovedFromProduct to false; the rebuild of the table it references changes neither outcome.
    [TestCase(true)]
    [TestCase(false)]
    public void AnUndeclaredKeyOnTheProductsOwnTable_FollowsDropForeignKeysRemovedFromProduct_AsTheInPlacePathDoes(bool dropRemoved)
    {
        using var r = Seeded();
        string Json(string valType) => dropRemoved
            ? r.Json(valType, child: true)
            : r.Json(valType, child: true).Replace($"\"Name\": \"{r.Child}\",", $"\"Name\": \"{r.Child}\", \"DropForeignKeysRemovedFromProduct\": false,");
        Assert.That(Json("VARCHAR(50)"), dropRemoved ? Does.Not.Contain("DropForeignKeysRemovedFromProduct") : Does.Contain("DropForeignKeysRemovedFromProduct"));
        Deploy(r, Json("VARCHAR(50)"));
        r.Exec($"ALTER TABLE `{r.Child}` ADD CONSTRAINT `fk_extra_{r.Uid}` FOREIGN KEY (`ParentId`) REFERENCES `{r.Parent}` (`Id`)");

        Deploy(r, Json("VARCHAR(60)"));

        Assert.Multiple(() =>
        {
            Assert.That(r.Key(r.Child, r.ChildKey), Is.Not.Null, "the declared key is back" + r.Why());
            Assert.That(r.Key(r.Child, $"fk_extra_{r.Uid}"), dropRemoved ? Is.Null : Is.Not.Null,
                dropRemoved ? "an undeclared key on a declared table is dropped" : "the table keeps keys the package does not declare");
            Assert.That(r.SetAside(r.Child), Is.EqualTo("0"));
        });
    }

    [Test]
    public void AKeyThisProductRemovedFromItsPackage_IsDropped_AsTheInPlacePathDropsIt()
    {
        using var r = Seeded();
        Deploy(r, r.Json("VARCHAR(50)", child: true, childKey: $"fk_gone_{r.Uid}"));
        Assert.That(r.Key(r.Child, $"fk_gone_{r.Uid}"), Is.Not.Null, "setup: the product declared and owns the key" + r.Why());

        Deploy(r, r.Json("VARCHAR(60)", child: true, childKey: r.ChildKey));

        Assert.Multiple(() =>
        {
            Assert.That(r.Key(r.Child, r.ChildKey), Is.Not.Null, r.Why());
            Assert.That(r.Key(r.Child, $"fk_gone_{r.Uid}"), Is.Null, "the key the product removed stays removed");
            Assert.That(r.SetAside(r.Child), Is.EqualTo("0"));
        });
    }

    // Alone, because another fixture's deploy into the same database would restore the key before the index goes.
    [Test]
    [NonParallelizable]
    public void AKeySetAsideByARunThatStoppedBeforeTheForeignKeyPass_IsRestoredByTheNextRun()
    {
        // The run stops right after the rebuild with the key set aside, and the table loses its unique index before the next one.
        using var r = Seeded(uniqueCode: true);
        r.Exec($@"CREATE TABLE `{r.Other}` (`Id` INT NOT NULL PRIMARY KEY, `Code` VARCHAR(20) NULL,
                    CONSTRAINT `fk_code_{r.Uid}` FOREIGN KEY (`Code`) REFERENCES `{r.Parent}` (`Code`));");
        var esc = r.Json("VARCHAR(60)", uniqueCode: true).Replace("'", "''");
        r.Exec($"CALL SchemaSmith_ParseTableJson('{r.Db}', '{esc}')");
        r.Exec($"CALL SchemaSmith_RebuildTable('{r.Db}', '{r.Parent}', 0)");
        Assert.That(r.Key(r.Other, $"fk_code_{r.Uid}"), Is.Null, "setup: the run stopped with the key set aside");
        r.Exec($"ALTER TABLE `{r.Parent}` DROP INDEX `uq_code`");

        // Another product deploys before this one runs again: the table has no index for the key, so the
        // key cannot come back -- and that must not fail a deploy that has nothing to do with it.
        Assert.DoesNotThrow(() => Deploy(r, $$"""
[ { "Name": "unrel_{{r.Uid}}", "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false } ] } ]
""", productName: $"Unrelated_{r.Uid}"));
        Assert.That(r.SetAside(r.Other), Is.EqualTo("1"), "and the key waits");

        Deploy(r, r.Json("VARCHAR(60)", uniqueCode: true));

        Assert.Multiple(() =>
        {
            Assert.That(r.Key(r.Other, $"fk_code_{r.Uid}"), Is.Not.Null, r.Why());
            Assert.That(r.SetAside(r.Other), Is.EqualTo("0"));
        });
    }

    // MySQL and MariaDB DDL is not transactional, so another deploy's foreign-key pass can run while a rebuild sits between
    // recording its keys and dropping them. That pass saw each key still on its table, cleared the record as done with,
    // and the rebuild then dropped the key with nothing left to restore it. The rebuild holds this lock for that span.
    [Test]
    public void AKeyStillOnItsTableMidRebuild_IsLeftRecorded_UntilTheRebuildFinishes()
    {
        using var r = Seeded();
        r.Exec($@"CREATE TABLE `{r.Other}` (`Id` INT NOT NULL PRIMARY KEY, `ParentId` INT NULL,
                    CONSTRAINT `fk_mid_{r.Uid}` FOREIGN KEY (`ParentId`) REFERENCES `{r.Parent}` (`Id`));");
        using var rebuilding = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(_connectionString);
        rebuilding.Open();
        using var lockCmd = rebuilding.CreateCommand();
        lockCmd.CommandText = $"SELECT GET_LOCK(CONCAT('ss_rbfk_', LEFT(SHA2(CONCAT('{r.Db}', '.', '{r.Parent}'), 256), 32)), 5)";
        Assert.That(Convert.ToInt32(lockCmd.ExecuteScalar()), Is.EqualTo(1), "setup: the rebuild's lock is held");
        // Recorded under the lock, as a rebuild records: another worker's pass would otherwise clear it first.
        r.Exec($@"INSERT INTO SchemaSmith_RebuildSetAsideForeignKeys (ChildSchema, ChildTable, KeyName, ParentSchema, ParentTable, ChildColumnNames, ReferencedColumnNames, DeleteRule, UpdateRule, Declared)
                  VALUES ('{r.Db}', '{r.Other}', 'fk_mid_{r.Uid}', '{r.Db}', '{r.Parent}', '[""ParentId""]',
                          '[""Id""]', 'RESTRICT', 'RESTRICT', 0)");

        r.Exec("DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()");
        Deploy(r, $$"""
[ { "Name": "unrel_{{r.Uid}}", "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false } ] } ]
""", productName: $"Unrelated_{r.Uid}");
        Assert.Multiple(() =>
        {
            Assert.That(r.SetAside(r.Other), Is.EqualTo("1"), "the record waits for the rebuild");
            Assert.That(r.Log(), Does.Contain("another deploy is still rebuilding"));
        });

        lockCmd.CommandText = $"SELECT RELEASE_LOCK(CONCAT('ss_rbfk_', LEFT(SHA2(CONCAT('{r.Db}', '.', '{r.Parent}'), 256), 32)))";
        lockCmd.ExecuteScalar();
        Deploy(r, $$"""
[ { "Name": "unrel_{{r.Uid}}", "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false } ] } ]
""", productName: $"Unrelated_{r.Uid}");
        Assert.Multiple(() =>
        {
            Assert.That(r.SetAside(r.Other), Is.EqualTo("0"), "once it has finished, a key on its table is done with");
            Assert.That(r.Key(r.Other, $"fk_mid_{r.Uid}"), Is.Not.Null, r.Why());
        });
    }

    // A deploy reads a set-aside record and then waits for its lock; the deploy holding the lock can clear the record as a
    // key its product removed. The waiting deploy then restored the key from its own copy and undid the removal.
    [Test]
    public void ARecordClearedWhileAnotherDeployWaitsForItsLock_IsNotRestoredByThatDeploy()
    {
        using var r = Seeded();
        var key = $"fk_cleared_{r.Uid}";
        var lockName = $"CONCAT('ss_rbfk_', LEFT(SHA2(CONCAT('{r.Db}', '.', '{r.Parent}'), 256), 32))";
        r.Exec($"CREATE TABLE `{r.Other}` (`Id` INT NOT NULL PRIMARY KEY, `ParentId` INT NULL)");
        using var holder = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(_connectionString);
        holder.Open();
        using var holderCmd = holder.CreateCommand();
        holderCmd.CommandText = $"USE `{r.Db}`; SELECT GET_LOCK({lockName}, 5)";
        Assert.That(Convert.ToInt32(holderCmd.ExecuteScalar()), Is.EqualTo(1), "setup: the lock is held");
        r.Exec($@"INSERT INTO SchemaSmith_RebuildSetAsideForeignKeys (ChildSchema, ChildTable, KeyName, ParentSchema, ParentTable, ChildColumnNames, ReferencedColumnNames, DeleteRule, UpdateRule, Declared)
                  VALUES ('{r.Db}', '{r.Other}', '{key}', '{r.Db}', '{r.Parent}', '[""ParentId""]', '[""Id""]', 'RESTRICT', 'RESTRICT', 0)");
        var deployId = r.Scalar("SELECT CONNECTION_ID()");

        var deploy = System.Threading.Tasks.Task.Run(() => Deploy(r, $$"""
[ { "Name": "unrel_{{r.Uid}}", "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false } ] } ]
""", productName: $"Unrelated_{r.Uid}"));
        holderCmd.CommandText = $"SELECT COUNT(*) FROM INFORMATION_SCHEMA.PROCESSLIST WHERE ID = {deployId} AND STATE LIKE '%User lock%'";
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        while (Convert.ToInt64(holderCmd.ExecuteScalar()) == 0 && !deploy.IsCompleted && waiting.Elapsed < TimeSpan.FromSeconds(8))
            System.Threading.Thread.Sleep(50);
        Assert.That(deploy.IsCompleted, Is.False, "setup: the deploy should be waiting for the lock" + (deploy.Exception == null ? "" : ": " + deploy.Exception.GetBaseException().Message));
        holderCmd.CommandText = $"DELETE FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE ChildTable = '{r.Other}' AND KeyName = '{key}'; SELECT RELEASE_LOCK({lockName})";
        holderCmd.ExecuteScalar();

        Assert.DoesNotThrow(() => deploy.Wait(TimeSpan.FromMinutes(2)));
        Assert.That(r.Key(r.Other, key), Is.Null, "a record cleared while this deploy waited is not restored by it" + r.Why());
    }

    // A deploy that declares a key a rebuild set aside found it missing and added it in its batch; another deploy's
    // restore put it back between the look and the ADD, and the batch failed on the name (1826 on the MySQL 8.0.15 band).
    // The other session holds the tables locked so this deploy's ADD waits after it has looked, then adds the key itself.
    [Test]
    public void ADeclaredKeyAnotherDeployRestoresFirst_DoesNotFailTheDeployThatDeclaresIt()
    {
        using var r = Seeded();
        var key = $"fk_decl_{r.Uid}";
        r.Exec($"CREATE TABLE `{r.Other}` (`Id` INT NOT NULL PRIMARY KEY, `ParentId` INT NULL)");
        var json = $$"""
[ { "Name": "{{r.Other}}",
    "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false }, { "Name": "ParentId", "DataType": "INT", "Nullable": true } ],
    "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "Id" } ],
    "ForeignKeys": [ { "Name": "{{key}}", "Columns": "ParentId", "RelatedTable": "{{r.Parent}}", "RelatedColumns": "Id" } ] } ]
""";
        r.Exec($"CALL SchemaSmith_ParseTableJson('{r.Db}', '{json.Replace("'", "''")}')");
        r.Exec("DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()");
        r.Exec("DELETE FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID()");
        var deployId = r.Scalar("SELECT CONNECTION_ID()");

        using var other = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(_connectionString);
        other.Open();
        using var otherCmd = other.CreateCommand();
        otherCmd.CommandText = $"USE `{r.Db}`; LOCK TABLES `{r.Other}` WRITE, `{r.Parent}` WRITE";
        otherCmd.ExecuteNonQuery();
        // Recorded only now: every deploy restores every set-aside key, so a row visible before the lock let another test's
        // deploy put the key back first and left this one nothing to wait on.
        r.Exec($@"INSERT INTO SchemaSmith_RebuildSetAsideForeignKeys (ChildSchema, ChildTable, KeyName, ParentSchema, ParentTable, ChildColumnNames, ReferencedColumnNames, DeleteRule, UpdateRule, Declared)
                  VALUES ('{r.Db}', '{r.Other}', '{key}', '{r.Db}', '{r.Parent}', '[""ParentId""]', '[""Id""]', 'RESTRICT', 'RESTRICT', 1)");

        // Retried as a deploy retries it: another worker's DDL in the shared database can make its catalog read skip a
        // table (1684), which a deploy recovers from.
        var deploy = System.Threading.Tasks.Task.Run(() => TransientRetry.Run(() =>
            r.Exec($"CALL SchemaSmith_ForeignKeyQuench('Declares_{r.Uid}', '{r.Db}', 0, 0, 1)")));
        // Add the key only once the deploy's own ADD is waiting: it has already looked, and found no key.
        otherCmd.CommandText = $"SELECT COUNT(*) FROM INFORMATION_SCHEMA.PROCESSLIST WHERE ID = {deployId} AND INFO LIKE '%ADD CONSTRAINT%' AND STATE LIKE '%metadata lock%'";
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        while (Convert.ToInt64(otherCmd.ExecuteScalar()) == 0 && !deploy.IsCompleted && waiting.Elapsed < TimeSpan.FromSeconds(60))
            System.Threading.Thread.Sleep(100);
        Assert.That(deploy.IsCompleted, Is.False, "setup: the deploy should be waiting at its ADD" + (deploy.Exception == null ? "" : ": " + deploy.Exception.GetBaseException().Message));
        otherCmd.CommandText = $"ALTER TABLE `{r.Other}` ADD CONSTRAINT `{key}` FOREIGN KEY (`ParentId`) REFERENCES `{r.Parent}` (`Id`); UNLOCK TABLES";
        otherCmd.ExecuteNonQuery();

        // The deploy holds r.Conn until it finishes, so nothing reads through it before the wait.
        Exception? failure = null;
        try { deploy.Wait(TimeSpan.FromMinutes(2)); }
        catch (AggregateException ex) { failure = ex; }
        Assert.That(failure, Is.Null, () => "the declared key is there, so there is nothing for this deploy to fail on: "
                                             + failure?.GetBaseException().Message + r.Why());
        Assert.Multiple(() =>
        {
            Assert.That(r.Key(r.Other, key), Is.Not.Null, r.Why());
            Assert.That(r.SetAside(r.Other), Is.EqualTo("0"), "a key back on its table is done with");
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM SchemaSmith_ChangeAudit WHERE SessionId = CONNECTION_ID() AND ObjectName LIKE '%{key}' AND ActionType = 'created'"),
                Is.EqualTo("0"), "this deploy did not create the key, so it does not report creating it");
        });
    }

    // A pass that read the key as still on its table, and only then found the lock free, had seen it before the rebuild
    // dropped it and cleared the record: the key was gone for good (twice on the MySQL 5.7.22 band). The pass now takes
    // the lock before it looks, so a rebuild that finishes while the pass waits leaves it a key to put back.
    [Test]
    public void AKeyARebuildDropsWhileAPassWaits_IsRestoredByThatPass()
    {
        using var r = Seeded();
        r.Exec($@"CREATE TABLE `{r.Other}` (`Id` INT NOT NULL PRIMARY KEY, `ParentId` INT NULL,
                    CONSTRAINT `fk_wait_{r.Uid}` FOREIGN KEY (`ParentId`) REFERENCES `{r.Parent}` (`Id`));");
        using var rebuilding = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(_connectionString);
        rebuilding.Open();
        rebuilding.ChangeDatabase(r.Db);
        using var lockCmd = rebuilding.CreateCommand();
        lockCmd.CommandText = $"SELECT GET_LOCK(CONCAT('ss_rbfk_', LEFT(SHA2(CONCAT('{r.Db}', '.', '{r.Parent}'), 256), 32)), 5)";
        Assert.That(Convert.ToInt32(lockCmd.ExecuteScalar()), Is.EqualTo(1), "setup: the rebuild's lock is held");
        // Recorded under the lock, as a rebuild records: another worker's pass would otherwise clear it first.
        r.Exec($@"INSERT INTO SchemaSmith_RebuildSetAsideForeignKeys (ChildSchema, ChildTable, KeyName, ParentSchema, ParentTable, ChildColumnNames, ReferencedColumnNames, DeleteRule, UpdateRule, Declared)
                  VALUES ('{r.Db}', '{r.Other}', 'fk_wait_{r.Uid}', '{r.Db}', '{r.Parent}', '[""ParentId""]',
                          '[""Id""]', 'RESTRICT', 'RESTRICT', 0)");

        // The rebuild finishes while the deploy is under way: its key dropped, then its lock released.
        var finish = System.Threading.Tasks.Task.Run(() =>
        {
            System.Threading.Thread.Sleep(1500);
            lockCmd.CommandText = $"ALTER TABLE `{r.Other}` DROP FOREIGN KEY `fk_wait_{r.Uid}`";
            lockCmd.ExecuteNonQuery();
            lockCmd.CommandText = $"SELECT RELEASE_LOCK(CONCAT('ss_rbfk_', LEFT(SHA2(CONCAT('{r.Db}', '.', '{r.Parent}'), 256), 32)))";
            lockCmd.ExecuteScalar();
        });
        Deploy(r, $$"""
[ { "Name": "unrel_{{r.Uid}}", "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false } ] } ]
""", productName: $"Unrelated_{r.Uid}");
        finish.Wait();

        Assert.Multiple(() =>
        {
            Assert.That(r.Key(r.Other, $"fk_wait_{r.Uid}"), Is.Not.Null, r.Why());
            Assert.That(r.SetAside(r.Other), Is.EqualTo("0"));
        });
    }

    // ---- rows the deploy did not write -------------------------------------------------------------------------------
    // The table of set-aside keys is writable by any account with data rights on the database, and the next deploy runs
    // with the rights of whoever deploys. A row this run did not write is restored only from checked parts, and only when
    // its table is in this database; anything else is named, left in place and not run.

    private const string Unrelated = """[ { "Name": "unrel_{0}", "Columns": [ { "Name": "Id", "DataType": "INT", "Nullable": false } ] } ]""";

    private void DeployUnrelated(Run r) => Deploy(r, Unrelated.Replace("{0}", r.Uid), productName: $"Unrelated_{r.Uid}");

    private static string Lit(string value) => "'" + value.Replace("\\", "\\\\").Replace("'", "''") + "'";

    private static void Plant(Run r, string childSchema, string childTable, string key, string parentSchema,
                              string childColumns, string referencedColumns, string deleteRule, string updateRule = "RESTRICT")
        => r.Exec("INSERT INTO SchemaSmith_RebuildSetAsideForeignKeys (ChildSchema, ChildTable, KeyName, ParentSchema, ParentTable, "
                  + "ChildColumnNames, ReferencedColumnNames, DeleteRule, UpdateRule, Declared) VALUES ("
                  + $"{Lit(childSchema)}, {Lit(childTable)}, {Lit(key)}, {Lit(parentSchema)}, {Lit(r.Parent)}, "
                  + $"{Lit(childColumns)}, {Lit(referencedColumns)}, {Lit(deleteRule)}, {Lit(updateRule)}, 0)");

    private static string Recorded(Run r, string key) => r.Scalar($"SELECT COUNT(*) FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE KeyName = {Lit(key)}") ?? "";

    // Each is what an account with data rights could write to make the next deploy run more than a foreign key: an extra
    // clause in the action, the columns or the referenced columns, a second statement, a referenced table elsewhere.
    [TestCase("action", "[\"ParentId\"]", "[\"Id\"]", "CASCADE, DROP COLUMN `Secret`", "is not one a foreign key can have")]
    [TestCase("second", "[\"ParentId\"]", "[\"Id\"]", "RESTRICT; DROP TABLE {other}", "is not one a foreign key can have")]
    [TestCase("columns", "[\"ParentId`) REFERENCES `{parent}` (`Id`), DROP COLUMN `Secret`, ADD INDEX (`ParentId\"]", "[\"Id\"]", "RESTRICT", "are not columns of")]
    [TestCase("refcols", "[\"ParentId\"]", "[\"Id`), DROP COLUMN `Secret\"]", "RESTRICT", "referenced columns are not columns of")]
    [TestCase("notlist", "[\"ParentId\"]", "`Id`) , DROP COLUMN `Secret`", "RESTRICT", "referenced columns are not columns of")]
    [TestCase("parent", "[\"ParentId\"]", "[\"Id\"]", "RESTRICT", "outside this database")]
    public void ARowTheDeployDidNotWrite_ThatDoesNotCheckOut_IsNamed_AndChangesNothing(string shape, string childColumns, string referencedColumns,
                                                                                    string deleteRule, string expected)
    {
        using var r = Seeded();
        var key = $"fk_{shape}_{r.Uid}";
        r.Exec($"CREATE TABLE `{r.Other}` (`Id` INT NOT NULL PRIMARY KEY, `ParentId` INT NULL, `Secret` INT NULL, KEY (`ParentId`))");
        if (shape == "parent") r.Exec($"CREATE DATABASE `{r.OtherDb}`; CREATE TABLE `{r.OtherDb}`.`{r.Parent}` (`Id` INT NOT NULL PRIMARY KEY)");
        Plant(r, r.Db, r.Other, key, shape == "parent" ? r.OtherDb : r.Db,
              childColumns.Replace("{parent}", r.Parent), referencedColumns, deleteRule.Replace("{other}", r.Other));
        r.Exec("DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()");

        DeployUnrelated(r);

        Assert.Multiple(() =>
        {
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = '{r.Db}' AND TABLE_NAME = '{r.Other}' AND COLUMN_NAME = 'Secret'"),
                Is.EqualTo("1"), "the planted clause ran: the column is gone" + r.Why());
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS WHERE TABLE_SCHEMA = '{r.Db}' AND CONSTRAINT_NAME = '{key}'"),
                Is.EqualTo("0"), "a key was added from the planted row");
            Assert.That(r.Log(), Does.Contain(key).And.Contain(expected), "the row is named, with why it is not restored");
            Assert.That(Recorded(r, key), Is.EqualTo("1"), "the row is left for a person to review");
        });
    }

    // On MySQL and MariaDB a key in another database can reference this one. A row naming one that this run did not set
    // aside could add, with checks off, a CASCADE key that deletes rows in a table the writer has no rights on.
    [Test]
    public void ARowTheDeployDidNotWrite_ForAKeyInAnotherDatabase_IsReportedWithItsStatement_NotAdded()
    {
        using var r = Seeded();
        var key = $"fk_planted_xdb_{r.Uid}";
        r.Exec($"CREATE DATABASE `{r.OtherDb}`; CREATE TABLE `{r.OtherDb}`.`c` (`Id` INT NOT NULL PRIMARY KEY, `ParentId` INT NULL, KEY (`ParentId`))");
        Plant(r, r.OtherDb, "c", key, r.Db, "[\"ParentId\"]", "[\"Id\"]", "CASCADE");
        r.Exec("DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()");

        DeployUnrelated(r);

        Assert.Multiple(() =>
        {
            Assert.That(r.Scalar($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS WHERE TABLE_SCHEMA = '{r.OtherDb}' AND CONSTRAINT_NAME = '{key}'"),
                Is.EqualTo("0"), "the key was added to a table in another database" + r.Why());
            Assert.That(r.Log(), Does.Contain($"WARNING: Not restoring foreign key {r.OtherDb}.c.{key}").And.Contain("another database")
                .And.Contain($"ALTER TABLE `{r.OtherDb}`.`c` ADD CONSTRAINT `{key}` FOREIGN KEY (`ParentId`) REFERENCES `{r.Db}`.`{r.Parent}` (`Id`) ON DELETE CASCADE ON UPDATE RESTRICT"));
            Assert.That(Recorded(r, key), Is.EqualTo("1"), "the row is left for a person to review");
        });
    }

    // A row can outlive its database. It names a table that no longer exists, so it is cleared, and it does not stop the
    // deploy: one unreadable row failed every foreign-key pass in the database until someone deleted it.
    [Test]
    public void ARowForADatabaseThatIsGone_IsCleared_AndDoesNotStopTheDeploy()
    {
        using var r = Seeded();
        var key = $"fk_gone_db_{r.Uid}";
        Plant(r, r.OtherDb, "c", key, r.Db, "[\"ParentId\"]", "[\"Id\"]", "RESTRICT");

        Assert.DoesNotThrow(() => DeployUnrelated(r), "a row for a database that is gone failed the deploy" + r.Why());

        Assert.That(Recorded(r, key), Is.EqualTo("0"), "the row names a table that no longer exists, so it is cleared");
    }

    // A run that stopped after setting its keys aside leaves rows no later session wrote; one whose table is in this
    // database and whose parts check out is put back by the next deploy, from another session.
    [Test]
    public void AKeySetAsideByARunThatStopped_IsRestoredByADeployInAnotherSession()
    {
        using var r = Seeded();
        var key = $"fk_left_{r.Uid}";
        r.Exec($@"CREATE TABLE `{r.Other}` (`Id` INT NOT NULL PRIMARY KEY, `ParentId` INT NULL,
                    CONSTRAINT `{key}` FOREIGN KEY (`ParentId`) REFERENCES `{r.Parent}` (`Id`) ON DELETE SET NULL)");
        using (var stopped = new Run(Platform, _connectionString, _mainDb))
        {
            stopped.Exec($"CALL SchemaSmith_ParseTableJson('{r.Db}', '{r.Json("VARCHAR(60)").Replace("'", "''")}')");
            stopped.Exec($"CALL SchemaSmith_RebuildTable('{r.Db}', '{r.Parent}', 0)");
        }
        Assert.That(r.Key(r.Other, key), Is.Null, "setup: the run stopped with the key set aside");

        DeployUnrelated(r);

        Assert.Multiple(() =>
        {
            Assert.That(r.Key(r.Other, key), Is.EqualTo("SET NULL"), "the key is back, with its action" + r.Why());
            Assert.That(Recorded(r, key), Is.EqualTo("0"));
        });
    }

    // This run's own keys come back as it read them from the catalog, not as the table says by the time the pass reads it.
    [Test]
    public void AKeyThisRunSetAside_IsRestoredFromItsOwnCopy_WhateverItsRowSaysByThen()
    {
        using var r = Seeded();
        var key = $"fk_own_{r.Uid}";
        r.Exec($@"CREATE TABLE `{r.Other}` (`Id` INT NOT NULL PRIMARY KEY, `ParentId` INT NULL,
                    CONSTRAINT `{key}` FOREIGN KEY (`ParentId`) REFERENCES `{r.Parent}` (`Id`) ON DELETE CASCADE)");
        r.Exec($"CALL SchemaSmith_ParseTableJson('{r.Db}', '{r.Json("VARCHAR(60)").Replace("'", "''")}')");
        r.Exec($"CALL SchemaSmith_RebuildTable('{r.Db}', '{r.Parent}', 0)");
        using (var writer = new Run(Platform, _connectionString, _mainDb))
            writer.Exec($"UPDATE SchemaSmith_RebuildSetAsideForeignKeys SET ChildColumnNames = '[\"Secret\"]' WHERE KeyName = {Lit(key)}");

        TransientRetry.Run(() => r.Exec($"CALL SchemaSmith_ForeignKeyQuench('Own_{r.Uid}', '{r.Db}', 0, 0, 1)"));

        Assert.Multiple(() =>
        {
            Assert.That(r.Key(r.Other, key), Is.EqualTo("CASCADE"), "the key this run set aside is back as it was" + r.Why());
            Assert.That(Recorded(r, key), Is.EqualTo("0"));
        });
    }
}
