// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

#nullable enable
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using MySqlConnector;
using Schema.DataAccess;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// SchemaSmith_RebuildTable on the MySQL family: the shadow-copy-and-swap engine. It is the only thing in
/// SchemaSmith that destroys user data, so every test here asserts what the USER ends up holding -- rows,
/// identifiers, column order -- rather than which statements were emitted to get there.
///
/// The procedure reads the declared definition from the _SchemaSmith_Tables / _SchemaSmith_Columns /
/// _SchemaSmith_Indexes temporary tables that SchemaSmith_ParseTableJson populates, so each test runs the
/// real parse procedure on its own connection and then calls the rebuild on that same connection -- MySQL
/// temporary tables are session-scoped, so the working set is still there. That is the procedure's actual
/// contract; faking the temp tables would test a different procedure.
///
/// MySQL has no object id to compare across a rebuild (no OBJECT_ID, no OID), so where a test needs to
/// prove the table was ACTUALLY replaced it puts a live-only index on the table that the declaration does
/// not mention. RebuildTable never re-creates secondary indexes -- that is an invariant of all three
/// engines -- so the marker surviving means no rebuild happened and the row assertions were vacuous.
///
/// Nothing here elects a rebuild -- these call the procedure directly, which keeps the engine's own
/// behaviour (refusals, auto-increment, row preservation) separable from the policy that points it at a
/// table. The decision that elects one lives in ModifiedTableQuench and is covered by
/// RebuildDecisionSharedTests.
/// </summary>
[Category("Integration")]
public abstract class RebuildTableSharedTests : BaseTableQuenchTests
{
    private const string MarkerIndex = "ix_rebuild_marker";

    // ---- harness ------------------------------------------------------------

    private IDbConnection OpenMainDb()
    {
        var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(_connectionString);
        conn.Open();
        using var use = conn.CreateCommand();
        use.CommandText = $"USE `{_mainDb}`";
        use.ExecuteNonQuery();
        return conn;
    }

    private static string Lit(string value) => "'" + value.Replace("'", "''") + "'";

    private static string Uid() => Guid.NewGuid().ToString("N")[..8];

    /// <summary>
    /// Runs the genuine SchemaSmith_ParseTableJson, then calls the procedure under test on the same
    /// connection. Running the real parse rather than hand-building the temp tables is the point: the
    /// procedure consumes whatever the parse produces, and a hand-built working set would quietly diverge.
    /// </summary>
    protected void Rebuild(IDbCommand cmd, string json, string table, bool whatIf = false)
    {
        cmd.CommandTimeout = 300;
        cmd.CommandText = $"CALL SchemaSmith_ParseTableJson({Lit(_mainDb)}, {Lit(json)})";
        TransientRetry.Run(() => cmd.ExecuteNonQuery());

        cmd.CommandText = $"CALL SchemaSmith_RebuildTable({Lit(_mainDb)}, {Lit(table)}, {(whatIf ? 1 : 0)})";
        TransientRetry.Run(() => cmd.ExecuteNonQuery());
    }

    private static void Exec(IDbCommand cmd, string sql)
    {
        cmd.CommandTimeout = 300;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static object? Scalar(IDbCommand cmd, string sql)
    {
        cmd.CommandTimeout = 300;
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static long Long(IDbCommand cmd, string sql)
    {
        var v = Scalar(cmd, sql);
        return v == null || v == DBNull.Value ? -1 : Convert.ToInt64(v);
    }

    private static int Int(IDbCommand cmd, string sql) => (int)Long(cmd, sql);

    private static List<string> Strings(IDbCommand cmd, string sql)
    {
        cmd.CommandTimeout = 300;
        cmd.CommandText = sql;
        var results = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            results.Add(reader.IsDBNull(0) ? "<null>" : reader.GetValue(0).ToString() ?? "<null>");
        return results;
    }

    private int TableCount(IDbCommand cmd, string table)
        => Int(cmd, "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES "
                    + $"WHERE TABLE_SCHEMA = {Lit(_mainDb)} AND TABLE_NAME = {Lit(table)}");

    private int ColumnCount(IDbCommand cmd, string table, string column)
        => Int(cmd, "SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS "
                    + $"WHERE TABLE_SCHEMA = {Lit(_mainDb)} AND TABLE_NAME = {Lit(table)} AND COLUMN_NAME = {Lit(column)}");

    private int MarkerIndexCount(IDbCommand cmd, string table)
        => Int(cmd, "SELECT COUNT(*) FROM INFORMATION_SCHEMA.STATISTICS "
                    + $"WHERE TABLE_SCHEMA = {Lit(_mainDb)} AND TABLE_NAME = {Lit(table)} AND INDEX_NAME = {Lit(MarkerIndex)}");

    private List<string> DeployedOrder(IDbCommand cmd, string table)
        => Strings(cmd, "SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS "
                        + $"WHERE TABLE_SCHEMA = {Lit(_mainDb)} AND TABLE_NAME = {Lit(table)} ORDER BY ORDINAL_POSITION");

    private static int AuditCount(IDbCommand cmd, string objectName, string actionType)
        => Int(cmd, "SELECT COUNT(*) FROM SchemaSmith_ChangeAudit "
                    + $"WHERE ObjectName = {Lit(objectName)} AND ActionType = {Lit(actionType)}");

    /// <summary>
    /// MySQL caps SIGNAL's MESSAGE_TEXT at 128 characters, so the procedure logs the full explanation to
    /// SchemaSmith_StatusMessages and signals a short line. Refusal tests read both -- the short message
    /// has to name the table, the log has to name the reason.
    /// </summary>
    private static string StatusLog(IDbCommand cmd)
    {
        // GROUP_CONCAT truncates at 1024 bytes by default and the refusal line is the LAST one written, so
        // the parse's own progress messages would push it off the end of the string this reads. Raised
        // explicitly rather than relying on the procedure under test having raised it for its own use.
        Exec(cmd, "SET SESSION group_concat_max_len = 1000000");
        return Scalar(cmd, "SELECT GROUP_CONCAT(Message SEPARATOR ' | ') FROM SchemaSmith_StatusMessages "
                           + "WHERE SessionId = CONNECTION_ID()")?.ToString() ?? "";
    }

    private static void ClearStatusLog(IDbCommand cmd)
        => Exec(cmd, "DELETE FROM SchemaSmith_StatusMessages WHERE SessionId = CONNECTION_ID()");

    // ---- rows survive -------------------------------------------------------

    [Test]
    public void Rebuild_PreservesEveryRow_AndAuditsTheRebuild()
    {
        var table = $"RbRows_{Uid()}";
        using var conn = OpenMainDb();
        using var cmd = conn.CreateCommand();

        try
        {
            Exec(cmd, $@"
CREATE TABLE `{table}` (`Id` INT NOT NULL, `Val` VARCHAR(50) NULL, KEY `{MarkerIndex}` (`Val`));
INSERT INTO `{table}` (`Id`, `Val`) VALUES (1, 'one'), (2, 'two'), (3, NULL);");

            // The marker stands in for the object id the other two engines compare: it is on the LIVE
            // table, it is not in the declaration, and RebuildTable never re-creates secondary indexes.
            // Without it every row assertion below would pass just as happily on a procedure that returned
            // without doing anything at all.
            Assert.That(MarkerIndexCount(cmd, table), Is.EqualTo(1),
                "Setup precondition: the marker index must exist before the rebuild, or the replacement "
                + "assertion below proves nothing.");

            var json = $$"""
                [{
                    "Name": "{{table}}",
                    "Columns": [
                        {"Name": "Id", "DataType": "INT", "Nullable": false},
                        {"Name": "Val", "DataType": "VARCHAR(50)", "Nullable": true}
                    ]
                }]
                """;
            Rebuild(cmd, json, table);

            Assert.That(MarkerIndexCount(cmd, table), Is.EqualTo(0),
                "The table must actually have been replaced. A surviving marker index means the original "
                + "table object is still there and the row assertions below are vacuous.");

            Assert.That(Int(cmd, $"SELECT COUNT(*) FROM `{table}`"), Is.EqualTo(3),
                "Carrying the rows across IS the feature. A rebuild that loses rows is data destruction "
                + "with a successful exit code.");
            Assert.That(Strings(cmd, $"SELECT COALESCE(`Val`, '<null>') FROM `{table}` ORDER BY `Id`"),
                Is.EqualTo(new List<string> { "one", "two", "<null>" }),
                "Values must arrive intact and paired with the same keys -- a copy that shifts columns "
                + "would still produce three rows.");

            Assert.That(AuditCount(cmd, table, "rebuilt"), Is.EqualTo(1),
                "A rebuild replaces a table wholesale; the run manifest has to say so, or an operator "
                + "reading the audit sees a table that changed with nothing accounting for it.");

            Assert.That(TableCount(cmd, $"{table}_SchemaSmithRebuild"), Is.EqualTo(0),
                "The shadow table must not survive the swap.");
            Assert.That(TableCount(cmd, $"{table}_SchemaSmithOld"), Is.EqualTo(0),
                "The renamed-out original must not survive the swap.");
        }
        finally
        {
            Exec(cmd, $"DROP TABLE IF EXISTS `{table}`, `{table}_SchemaSmithRebuild`, `{table}_SchemaSmithOld`");
            conn.Close();
        }
    }

    // ---- the proven AUTO_INCREMENT defect ------------------------------------

    // The index that keys an AUTO_INCREMENT column outside the primary key goes into the shadow's CREATE whole, its
    // comment included (up to 1024 characters).
    [Test]
    public void Rebuild_KeepsAnAutoIncrementKeyWithALongComment()
    {
        var table = $"RbAutoKey_{Uid()}";
        var comment = new string('c', 600);
        using var conn = OpenMainDb();
        using var cmd = conn.CreateCommand();
        try
        {
            Exec(cmd, $"CREATE TABLE `{table}` (`Id` INT NOT NULL AUTO_INCREMENT, `Code` INT NOT NULL, PRIMARY KEY (`Code`), UNIQUE KEY `ux_id` (`Id`)); " +
                      $"INSERT INTO `{table}` (`Code`) VALUES (10), (20);");
            var json = $$"""
                [{
                    "Name": "{{table}}",
                    "Columns": [
                        {"Name": "Id", "DataType": "INT", "Nullable": false, "AutoIncrement": true},
                        {"Name": "Code", "DataType": "INT", "Nullable": false}
                    ],
                    "Indexes": [
                        {"Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "Code"},
                        {"Name": "ux_id", "Unique": true, "IndexColumns": "Id", "Comment": "{{comment}}"}
                    ]
                }]
                """;
            Rebuild(cmd, json, table);

            Assert.Multiple(() =>
            {
                Assert.That(Int(cmd, $"SELECT COUNT(*) FROM `{table}`"), Is.EqualTo(2), "the rows came across");
                Assert.That(Strings(cmd, "SELECT INDEX_COMMENT FROM INFORMATION_SCHEMA.STATISTICS " +
                                         $"WHERE TABLE_SCHEMA = {Lit(_mainDb)} AND TABLE_NAME = {Lit(table)} AND INDEX_NAME = 'ux_id'"),
                    Is.EqualTo(new List<string> { comment }), "with the key and its whole comment");
            });
        }
        finally
        {
            Exec(cmd, $"DROP TABLE IF EXISTS `{table}`");
        }
    }

    [Test]
    public void Rebuild_DoesNotReissueTheAutoIncrementOfADeletedHighestRow()
    {
        // THE regression test for the reseed defect. Ids 1-3 with id 3 deleted: the table's AUTO_INCREMENT
        // counter reads 4 (the NEXT value it will hand out) while max(id) is 2. Reseeding from the copied
        // data makes the next insert re-issue 3 -- an identifier the old table had already given to a row
        // that existed -- and nothing errors. Anything that recorded the old 3 (an audit row, an export, a
        // downstream system) then aliases two different entities. InnoDB will not even complain: it clamps
        // ALTER TABLE ... AUTO_INCREMENT upward to max+1, so the naive value is accepted as exactly the bug.
        var table = $"RbAutoInc_{Uid()}";
        using var conn = OpenMainDb();
        using var cmd = conn.CreateCommand();

        try
        {
            Exec(cmd, $@"
CREATE TABLE `{table}` (`Id` INT NOT NULL AUTO_INCREMENT, `Val` VARCHAR(50) NULL, PRIMARY KEY (`Id`));
INSERT INTO `{table}` (`Val`) VALUES ('a'), ('b'), ('c');
DELETE FROM `{table}` WHERE `Id` = 3;");

            // Guard the setup itself: if the seeding did not actually issue 3, the whole test is vacuous --
            // the next insert would get 4 for entirely innocent reasons and the assertion below would pass
            // while proving nothing.
            Assert.That(Long(cmd, "SELECT AUTO_INCREMENT FROM INFORMATION_SCHEMA.TABLES "
                                  + $"WHERE TABLE_SCHEMA = {Lit(_mainDb)} AND TABLE_NAME = {Lit(table)}"),
                Is.EqualTo(4L),
                "Setup precondition: the original counter must have issued 3 and stand at 4, and the row "
                + "must be gone.");
            Assert.That(Int(cmd, $"SELECT MAX(`Id`) FROM `{table}`"), Is.EqualTo(2),
                "Setup precondition: the surviving rows must stop at 2, so max(id) and the counter disagree.");

            var json = $$"""
                [{
                    "Name": "{{table}}",
                    "Columns": [
                        {"Name": "Id", "DataType": "INT", "Nullable": false, "AutoIncrement": true},
                        {"Name": "Val", "DataType": "VARCHAR(50)", "Nullable": true}
                    ],
                    "Indexes": [
                        {"Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "Id"}
                    ]
                }]
                """;
            Rebuild(cmd, json, table);

            Assert.That(Strings(cmd, $"SELECT CONCAT(`Id`, '=', `Val`) FROM `{table}` ORDER BY `Id`"),
                Is.EqualTo(new List<string> { "1=a", "2=b" }),
                "The surviving rows must keep the identifiers they already had -- renumbering them would "
                + "break every reference held outside the database.");

            Exec(cmd, $"INSERT INTO `{table}` (`Val`) VALUES ('d')");

            Assert.That(Int(cmd, $"SELECT `Id` FROM `{table}` WHERE `Val` = 'd'"), Is.EqualTo(4),
                "The next insert after a rebuild must continue from the counter the ORIGINAL table had "
                + "reached, not from the largest surviving row. Getting 3 here is the silent defect: the "
                + "value was already issued once.");
            Assert.That(Int(cmd, $"SELECT COUNT(*) FROM `{table}` WHERE `Id` = 3"), Is.EqualTo(0),
                "Id 3 was handed out before the rebuild and must never be handed out again.");
        }
        finally
        {
            Exec(cmd, $"DROP TABLE IF EXISTS `{table}`, `{table}_SchemaSmithRebuild`, `{table}_SchemaSmithOld`");
            conn.Close();
        }
    }

    // ---- new column ---------------------------------------------------------

    [Test]
    public void Rebuild_NewDeclaredColumn_ArrivesDefaultedInsteadOfBreakingTheCopy()
    {
        var table = $"RbNewCol_{Uid()}";
        using var conn = OpenMainDb();
        using var cmd = conn.CreateCommand();

        try
        {
            Exec(cmd, $@"
CREATE TABLE `{table}` (`Id` INT NOT NULL, `Val` VARCHAR(50) NULL);
INSERT INTO `{table}` (`Id`, `Val`) VALUES (1, 'one'), (2, 'two');");

            var json = $$"""
                [{
                    "Name": "{{table}}",
                    "Columns": [
                        {"Name": "Id", "DataType": "INT", "Nullable": false},
                        {"Name": "Val", "DataType": "VARCHAR(50)", "Nullable": true},
                        {"Name": "Added", "DataType": "INT", "Nullable": false, "Default": "42"},
                        {"Name": "AlsoAdded", "DataType": "VARCHAR(20)", "Nullable": true}
                    ]
                }]
                """;
            Rebuild(cmd, json, table);

            Assert.That(Int(cmd, $"SELECT COUNT(*) FROM `{table}`"), Is.EqualTo(2),
                "A column the live table does not have must not appear in the SELECT list -- if it did, "
                + "the copy would fail outright and take the rows with it.");
            Assert.That(Int(cmd, $"SELECT COUNT(*) FROM `{table}` WHERE `Added` = 42"), Is.EqualTo(2),
                "A new NOT NULL column with a DEFAULT must arrive at that default on every carried-over row.");
            Assert.That(Int(cmd, $"SELECT COUNT(*) FROM `{table}` WHERE `AlsoAdded` IS NULL"), Is.EqualTo(2),
                "A new nullable column with no default must arrive NULL rather than blocking the copy.");
            Assert.That(Strings(cmd, $"SELECT `Val` FROM `{table}` ORDER BY `Id`"),
                Is.EqualTo(new List<string> { "one", "two" }),
                "The pre-existing data must be unchanged by the arrival of new columns.");
        }
        finally
        {
            Exec(cmd, $"DROP TABLE IF EXISTS `{table}`, `{table}_SchemaSmithRebuild`, `{table}_SchemaSmithOld`");
            conn.Close();
        }
    }

    // ---- removed column -----------------------------------------------------

    [Test]
    public void Rebuild_ColumnRemovedFromTheDefinition_IsGoneAfterwards()
    {
        var table = $"RbDropCol_{Uid()}";
        using var conn = OpenMainDb();
        using var cmd = conn.CreateCommand();

        try
        {
            Exec(cmd, $@"
CREATE TABLE `{table}` (`Id` INT NOT NULL, `Keep` VARCHAR(50) NULL, `Obsolete` VARCHAR(50) NULL);
INSERT INTO `{table}` (`Id`, `Keep`, `Obsolete`) VALUES (1, 'kept', 'junk'), (2, 'also kept', 'junk');");

            Assert.That(ColumnCount(cmd, table, "Obsolete"), Is.EqualTo(1),
                "Setup precondition: the column being removed must exist beforehand.");

            var json = $$"""
                [{
                    "Name": "{{table}}",
                    "Columns": [
                        {"Name": "Id", "DataType": "INT", "Nullable": false},
                        {"Name": "Keep", "DataType": "VARCHAR(50)", "Nullable": true}
                    ]
                }]
                """;
            Rebuild(cmd, json, table);

            Assert.That(ColumnCount(cmd, table, "Obsolete"), Is.EqualTo(0),
                "A column the package no longer declares must not survive the rebuild -- it appears in "
                + "neither the shadow's CREATE nor the copy.");
            Assert.That(Strings(cmd, $"SELECT `Keep` FROM `{table}` ORDER BY `Id`"),
                Is.EqualTo(new List<string> { "kept", "also kept" }),
                "Dropping one column must not disturb the columns either side of it.");
        }
        finally
        {
            Exec(cmd, $"DROP TABLE IF EXISTS `{table}`, `{table}_SchemaSmithRebuild`, `{table}_SchemaSmithOld`");
            conn.Close();
        }
    }

    // ---- declared column order ---------------------------------------------

    [Test]
    public void Rebuild_HonoursDeclaredColumnOrder()
    {
        var table = $"RbOrder_{Uid()}";
        using var conn = OpenMainDb();
        using var cmd = conn.CreateCommand();

        try
        {
            Exec(cmd, $@"
CREATE TABLE `{table}` (`Alpha` INT NULL, `Bravo` INT NULL, `Charlie` INT NULL);
INSERT INTO `{table}` (`Alpha`, `Bravo`, `Charlie`) VALUES (1, 2, 3);");

            Assert.That(DeployedOrder(cmd, table), Is.EqualTo(new List<string> { "Alpha", "Bravo", "Charlie" }),
                "Setup precondition: the deployed order must START different from the declared order, or "
                + "the order assertion below would hold no matter what the procedure did.");

            // Declared in a deliberately different order from the deployed table.
            var json = $$"""
                [{
                    "Name": "{{table}}",
                    "Columns": [
                        {"Name": "Charlie", "DataType": "INT", "Nullable": true},
                        {"Name": "Alpha", "DataType": "INT", "Nullable": true},
                        {"Name": "Bravo", "DataType": "INT", "Nullable": true}
                    ]
                }]
                """;
            Rebuild(cmd, json, table);

            Assert.That(DeployedOrder(cmd, table), Is.EqualTo(new List<string> { "Charlie", "Alpha", "Bravo" }),
                "The rebuilt table must be laid out in the order the package file declares -- putting the "
                + "deployed order back is the one thing an in-place ALTER can never do.");
            Assert.That(Strings(cmd, $"SELECT CONCAT(`Alpha`, '/', `Bravo`, '/', `Charlie`) FROM `{table}`"),
                Is.EqualTo(new List<string> { "1/2/3" }),
                "Reordering the columns must move the DATA with them. A positional copy would land 3/1/2 "
                + "here and still report the right column order.");
        }
        finally
        {
            Exec(cmd, $"DROP TABLE IF EXISTS `{table}`, `{table}_SchemaSmithRebuild`, `{table}_SchemaSmithOld`");
            conn.Close();
        }
    }

    // ---- inbound foreign key ------------------------------------------------

    [Test]
    public void Rebuild_InboundForeignKey_DoesNotBlockTheRebuild_AndTheChildSurvives()
    {
        // MySQL rewrites a referencing foreign key to follow a RENAME TABLE, so after the swap the child is
        // constrained against the table that was moved aside. DROP TABLE then refuses while that key still
        // points at it -- which is what makes the problem visible rather than what causes it. This engine
        // drops the inbound keys AFTER the atomic swap (they are reversible work no longer, but the swap has
        // already happened) and leaves the re-add to the owning table's foreign-key pass.
        var uid = Uid();
        var parent = $"RbFkParent_{uid}";
        var child = $"RbFkChild_{uid}";
        var fkName = $"fk_rbfkchild_{uid}";
        using var conn = OpenMainDb();
        using var cmd = conn.CreateCommand();

        try
        {
            Exec(cmd, $@"
CREATE TABLE `{parent}` (`Id` INT NOT NULL, `Val` VARCHAR(50) NULL, PRIMARY KEY (`Id`));
INSERT INTO `{parent}` (`Id`, `Val`) VALUES (1, 'p1'), (2, 'p2');
CREATE TABLE `{child}` (`Id` INT NOT NULL, `ParentId` INT NOT NULL, PRIMARY KEY (`Id`),
  CONSTRAINT `{fkName}` FOREIGN KEY (`ParentId`) REFERENCES `{parent}` (`Id`));
INSERT INTO `{child}` (`Id`, `ParentId`) VALUES (10, 1), (11, 2);");

            var inboundKeyCount = "SELECT COUNT(DISTINCT CONSTRAINT_NAME) FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE "
                                  + $"WHERE REFERENCED_TABLE_SCHEMA = {Lit(_mainDb)} AND REFERENCED_TABLE_NAME = {Lit(parent)}";

            Assert.That(Int(cmd, inboundKeyCount), Is.EqualTo(1),
                "Setup precondition: an inbound foreign key must exist, or this test proves nothing.");

            var json = $$"""
                [{
                    "Name": "{{parent}}",
                    "Columns": [
                        {"Name": "Id", "DataType": "INT", "Nullable": false},
                        {"Name": "Val", "DataType": "VARCHAR(50)", "Nullable": true}
                    ],
                    "Indexes": [
                        {"Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "Id"}
                    ]
                }]
                """;
            Rebuild(cmd, json, parent);

            Assert.That(Int(cmd, $"SELECT COUNT(*) FROM `{parent}`"), Is.EqualTo(2),
                "The parent's rows must survive a rebuild the inbound key would otherwise have blocked.");
            Assert.That(Int(cmd, $"SELECT COUNT(*) FROM `{child}`"), Is.EqualTo(2),
                "The child table and its rows are not this rebuild's business and must be untouched.");

            Assert.That(TableCount(cmd, $"{parent}_SchemaSmithOld"), Is.EqualTo(0),
                "The renamed-out original must be gone. If the inbound key had not been dropped, the DROP "
                + "would have failed and this table would still be sitting there -- with the child "
                + "constrained against it instead of against the replacement.");

            Assert.That(AuditCount(cmd, $"{child}.{fkName}", "dropped"), Is.EqualTo(1),
                "A key this rebuild removed has to appear in the run manifest.");

            // The key -- not declared by this package -- is set aside for the foreign-key pass to put back; dropped and
            // left to the child's JSON, a key no package declares was gone for good. Any deploy in this database restores
            // a set-aside key, and the suite deploys concurrently, so by now it is either still recorded or already back
            // on the child against the replacement. The record holds the name as the server reports it, folded to lower
            // case under lower_case_table_names=1, so it is looked up without regard to case.
            var recorded = Scalar(cmd, "SELECT CONCAT_WS('|', Declared, ChildColumnNames, ReferencedColumnNames, ParentSchema, ParentTable) FROM SchemaSmith_RebuildSetAsideForeignKeys "
                                       + $"WHERE LOWER(ChildTable) = LOWER({Lit(child)}) AND KeyName = {Lit(fkName)}")?.ToString();
            if (recorded != null)
                Assert.That(recorded, Is.EqualTo($"0|[\"ParentId\"]|[\"Id\"]|{_mainDb}|{parent}"), "the key is recorded as its parts, with no definition text");
            else
                Assert.That(Int(cmd, "SELECT COUNT(*) FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS "
                                     + $"WHERE CONSTRAINT_SCHEMA = {Lit(_mainDb)} AND TABLE_NAME = {Lit(child)} "
                                     + $"AND CONSTRAINT_NAME = {Lit(fkName)} AND REFERENCED_TABLE_NAME = {Lit(parent)}"), Is.EqualTo(1),
                    "The key is neither set aside nor back on the child: it was lost.");
        }
        finally
        {
            Exec(cmd, $"DROP TABLE IF EXISTS `{child}`");
            Exec(cmd, $"DELETE FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE LOWER(ChildTable) = LOWER({Lit(child)})");
            Exec(cmd, $"DROP TABLE IF EXISTS `{parent}`, `{parent}_SchemaSmithRebuild`, `{parent}_SchemaSmithOld`");
            conn.Close();
        }
    }

    [Test]
    public void ASetAsideKeyWhoseChildAnotherSessionsDdlHolds_IsKept_AndRestoredOnceTheDdlEnds()
    {
        // The foreign-key pass forgets a set-aside key whose child table no longer exists. On MariaDB and MySQL 5.7 a
        // catalog read skips a table another session's DDL holds, so the child read as gone and the key's only record
        // was deleted. It must raise the skip instead (MySQL 8 reads through the lock, and the restore then waits on it),
        // keep the record, and restore the key once the DDL ends.
        var uid = Uid();
        var parent = $"SaParent_{uid}";
        var child = $"SaChild_{uid}";
        var fkName = $"fk_sachild_{uid}";
        using var conn = OpenMainDb();
        using var cmd = conn.CreateCommand();
        var recordCount = "SELECT COUNT(*) FROM SchemaSmith_RebuildSetAsideForeignKeys "
                          + $"WHERE LOWER(ChildTable) = LOWER({Lit(child)}) AND KeyName = {Lit(fkName)}";
        var keyCount = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS "
                       + $"WHERE CONSTRAINT_SCHEMA = {Lit(_mainDb)} AND TABLE_NAME = {Lit(child)} AND CONSTRAINT_NAME = {Lit(fkName)}";
        var restore = $"CALL SchemaSmith_ForeignKeyQuench({Lit("SetAside_" + uid)}, {Lit(_mainDb)}, 0, 0, 1)";
        try
        {
            Exec(cmd, $@"
CREATE TABLE `{parent}` (`Id` INT NOT NULL, PRIMARY KEY (`Id`));
CREATE TABLE `{child}` (`Id` INT NOT NULL, `ParentId` INT NOT NULL, PRIMARY KEY (`Id`), KEY `ix_parent` (`ParentId`));
CREATE TABLE `{child}_zPartner` (`Id` INT NOT NULL, PRIMARY KEY (`Id`));");
            // The pass runs on a parsed working set, as in a deploy; the key is not in it, so it is restored as set aside.
            var json = $$"""
                [{ "Name": "{{parent}}", "Columns": [ {"Name": "Id", "DataType": "INT", "Nullable": false} ],
                   "Indexes": [ {"Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "Id"} ] }]
                """;
            cmd.CommandText = $"CALL SchemaSmith_ParseTableJson({Lit(_mainDb)}, {Lit(json)})";
            TransientRetry.Run(() => cmd.ExecuteNonQuery());

            string? error = null;
            bool held;
            int recordsUnderHold;
            using (var hold = new MetadataLockHold(OpenMainDb, _mainDb, child, $"{child}_zPartner"))
            {
                held = hold.IsHeld();
                // Recorded under the hold, so no other deploy in this database restores the key before the pass under test reads it.
                Exec(cmd, "REPLACE INTO SchemaSmith_RebuildSetAsideForeignKeys (ChildSchema, ChildTable, KeyName, ParentSchema, ParentTable, ChildColumnNames, ReferencedColumnNames, DeleteRule, UpdateRule, Declared) "
                          + $"VALUES ({Lit(_mainDb)}, {Lit(child)}, {Lit(fkName)}, {Lit(_mainDb)}, {Lit(parent)}, '[\"ParentId\"]', '[\"Id\"]', 'RESTRICT', 'RESTRICT', 0)");
                // MySQL 8 does not skip, so its restore waits on the held child: a short lock wait ends that wait here.
                Exec(cmd, "SET SESSION lock_wait_timeout = 3");
                try { Exec(cmd, restore); }
                catch (DbException e) { error = e.Message; }
                finally { Exec(cmd, "SET SESSION lock_wait_timeout = DEFAULT"); }
                Exec(cmd, "SET @ss_skipped_database = NULL, @ss_skipped_table = NULL");
                recordsUnderHold = Int(cmd, recordCount);
                held = held && hold.IsHeld();
            }

            Assert.That(held, Is.True, "the RENAME did not hold its lock on the child through the pass; the test proved nothing");
            Assert.That(recordsUnderHold, Is.EqualTo(1),
                $"the set-aside key's record was deleted while another session's DDL held its child (the pass said: {error ?? "nothing"})");
            // And the pass stopped on the held child for the right reason, not some other failure: the skip, naming the child,
            // where the engine skips it, or the lock wait where it reads through the lock (which one varies by version).
            Assert.That(error ?? "(the pass under the hold raised nothing)",
                Does.Contain("was skipped since its definition is being modified").And.Contain(child).IgnoreCase
                    .Or.Contain("Lock wait timeout").IgnoreCase);

            TransientRetry.Run(() => Exec(cmd, restore));
            Assert.Multiple(() =>
            {
                Assert.That(Int(cmd, keyCount), Is.EqualTo(1), "once the DDL ended, the key is back on the child");
                Assert.That(Int(cmd, recordCount), Is.EqualTo(0), "and its record is cleared");
            });
        }
        finally
        {
            Exec(cmd, $"DELETE FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE LOWER(ChildTable) = LOWER({Lit(child)})");
            Exec(cmd, $"DROP TABLE IF EXISTS `{child}`, `{child}_zPartner`, `{parent}`");
            conn.Close();
        }
    }

    [Test]
    public void ASetAsideKeyWhoseParentAnotherSessionsDdlHolds_IsWaitedFor_NotReportedAsNamingMissingColumns()
    {
        // The same for the referenced table: on MariaDB and MySQL 5.7 a held parent reads as having no columns, so the pass
        // reported the key as naming columns its table does not have ("delete it once reviewed") instead of waiting.
        // It must raise the skip on the parent, keep the record, and restore the key once the DDL ends.
        var uid = Uid();
        var parent = $"SaParent_{uid}";
        var child = $"SaChild_{uid}";
        var fkName = $"fk_sachild_{uid}";
        using var conn = OpenMainDb();
        using var cmd = conn.CreateCommand();
        var recordCount = "SELECT COUNT(*) FROM SchemaSmith_RebuildSetAsideForeignKeys "
                          + $"WHERE LOWER(ChildTable) = LOWER({Lit(child)}) AND KeyName = {Lit(fkName)}";
        var keyCount = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS "
                       + $"WHERE CONSTRAINT_SCHEMA = {Lit(_mainDb)} AND TABLE_NAME = {Lit(child)} AND CONSTRAINT_NAME = {Lit(fkName)}";
        var restore = $"CALL SchemaSmith_ForeignKeyQuench({Lit("SetAside_" + uid)}, {Lit(_mainDb)}, 0, 0, 1)";
        try
        {
            Exec(cmd, $@"
CREATE TABLE `{parent}` (`Id` INT NOT NULL, PRIMARY KEY (`Id`));
CREATE TABLE `{child}` (`Id` INT NOT NULL, `ParentId` INT NOT NULL, PRIMARY KEY (`Id`), KEY `ix_parent` (`ParentId`));
CREATE TABLE `{parent}_zPartner` (`Id` INT NOT NULL, PRIMARY KEY (`Id`));");
            // The pass runs on a parsed working set, as in a deploy; the key is not in it, so it is restored as set aside.
            var json = $$"""
                [{ "Name": "{{parent}}", "Columns": [ {"Name": "Id", "DataType": "INT", "Nullable": false} ],
                   "Indexes": [ {"Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "Id"} ] }]
                """;
            cmd.CommandText = $"CALL SchemaSmith_ParseTableJson({Lit(_mainDb)}, {Lit(json)})";
            TransientRetry.Run(() => cmd.ExecuteNonQuery());

            string? error = null;
            bool held;
            int recordsUnderHold;
            using (var hold = new MetadataLockHold(OpenMainDb, _mainDb, parent, $"{parent}_zPartner"))
            {
                held = hold.IsHeld();
                // Recorded under the hold, so no other deploy in this database restores the key before the pass under test reads it.
                Exec(cmd, "REPLACE INTO SchemaSmith_RebuildSetAsideForeignKeys (ChildSchema, ChildTable, KeyName, ParentSchema, ParentTable, ChildColumnNames, ReferencedColumnNames, DeleteRule, UpdateRule, Declared) "
                          + $"VALUES ({Lit(_mainDb)}, {Lit(child)}, {Lit(fkName)}, {Lit(_mainDb)}, {Lit(parent)}, '[\"ParentId\"]', '[\"Id\"]', 'RESTRICT', 'RESTRICT', 0)");
                // MySQL 8 does not skip, so its restore waits on the held child: a short lock wait ends that wait here.
                Exec(cmd, "SET SESSION lock_wait_timeout = 3");
                try { Exec(cmd, restore); }
                catch (DbException e) { error = e.Message; }
                finally { Exec(cmd, "SET SESSION lock_wait_timeout = DEFAULT"); }
                Exec(cmd, "SET @ss_skipped_database = NULL, @ss_skipped_table = NULL");
                recordsUnderHold = Int(cmd, recordCount);
                held = held && hold.IsHeld();
            }

            Assert.That(held, Is.True, "the RENAME did not hold its lock on the parent through the pass; the test proved nothing");
            Assert.That(recordsUnderHold, Is.EqualTo(1),
                $"the set-aside key's record was deleted while another session's DDL held its parent (the pass said: {error ?? "nothing"})");
            // And the pass stopped on the held parent for the right reason, not some other failure: the skip, naming the child,
            // where the engine skips it, or the lock wait where it reads through the lock (which one varies by version).
            Assert.That(error ?? "(the pass under the hold raised nothing)",
                Does.Contain("was skipped since its definition is being modified").And.Contain(parent).IgnoreCase
                    .Or.Contain("Lock wait timeout").IgnoreCase);

            TransientRetry.Run(() => Exec(cmd, restore));
            Assert.Multiple(() =>
            {
                Assert.That(Int(cmd, keyCount), Is.EqualTo(1), "once the DDL ended, the key is back on the child");
                Assert.That(Int(cmd, recordCount), Is.EqualTo(0), "and its record is cleared");
            });
        }
        finally
        {
            Exec(cmd, $"DELETE FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE LOWER(ChildTable) = LOWER({Lit(child)})");
            Exec(cmd, $"DROP TABLE IF EXISTS `{child}`, `{parent}_zPartner`, `{parent}`");
            conn.Close();
        }
    }

    // ---- refusal ------------------------------------------------------------

    [Test]
    public void Rebuild_ParkedOldTableInTheWay_IsRefused_AndTheErrorNamesTheTable()
    {
        // A parked old table is what a rebuild stopped after its swap leaves: it holds the pre-rebuild rows, so
        // it is the operator's to inspect, and this refusal stops the next run overwriting it.
        var table = $"RbCollide_{Uid()}";
        using var conn = OpenMainDb();
        using var cmd = conn.CreateCommand();

        try
        {
            Exec(cmd, $@"
CREATE TABLE `{table}` (`Id` INT NOT NULL, `Val` VARCHAR(50) NULL, KEY `{MarkerIndex}` (`Val`));
INSERT INTO `{table}` (`Id`, `Val`) VALUES (1, 'one'), (2, 'two');
CREATE TABLE `{table}_SchemaSmithOld` (`Id` INT NOT NULL);");

            Assert.That(TableCount(cmd, $"{table}_SchemaSmithOld"), Is.EqualTo(1),
                "Setup precondition: the parked old table must exist, or the refusal below is not being tested.");

            var json = $$"""
                [{
                    "Name": "{{table}}",
                    "Columns": [
                        {"Name": "Id", "DataType": "INT", "Nullable": false},
                        {"Name": "Val", "DataType": "VARCHAR(50)", "Nullable": true}
                    ]
                }]
                """;

            ClearStatusLog(cmd);
            var ex = Assert.Throws<MySqlException>(() => Rebuild(cmd, json, table));

            // Asserted non-null first so a failure names the missing message rather than reporting a
            // string mismatch against null.
            Assert.That(ex, Is.Not.Null);
            Assert.That(ex!.Message, Does.Contain(table),
                $"The refusal must name the table, since a deploy touches many. Got: '{ex.Message}'.");

            var log = StatusLog(cmd);
            Assert.That(log, Does.Contain("already in use"),
                "MySQL truncates a signalled message at 128 characters, so the reason lives in the run log. "
                + $"It has to say what is in the way. Log: {log}");
            Assert.That(log, Does.Contain("a rebuild stopped after its swap parked the table as it was"), $"And why. Log: {log}");

            Assert.That(Int(cmd, $"SELECT COUNT(*) FROM `{table}`"), Is.EqualTo(2),
                "The refusal must fire BEFORE any DDL -- the table and its rows must be exactly as they were.");
            Assert.That(MarkerIndexCount(cmd, table), Is.EqualTo(1),
                "And the table object itself must be the original one, not a replacement built anyway.");
            Assert.That(TableCount(cmd, $"{table}_SchemaSmithOld"), Is.EqualTo(1),
                "The parked old table must be left where it is: it holds the pre-rebuild rows.");

            // A preview that hid the refusal would tell the operator a rebuild is available where it is not.
            var whatIfEx = Assert.Throws<MySqlException>(() => Rebuild(cmd, json, table, whatIf: true));
            Assert.That(whatIfEx, Is.Not.Null);
            Assert.That(whatIfEx!.Message, Does.Contain(table),
                $"WhatIf must surface the impossibility rather than printing a rebuild that could never "
                + $"run. Got: '{whatIfEx.Message}'.");
        }
        finally
        {
            Exec(cmd, $"DROP TABLE IF EXISTS `{table}`, `{table}_SchemaSmithRebuild`, `{table}_SchemaSmithOld`");
            ClearStatusLog(cmd);
            conn.Close();
        }
    }

    // ---- a shadow stranded before the swap ------------------------------------

    private static string TwoColumnJson(string table, string? alsoDeclared = null)
    {
        var declared = "{\"Name\": \"" + table + "\", \"Columns\": [{\"Name\": \"Id\", \"DataType\": \"INT\", \"Nullable\": false}, "
                       + "{\"Name\": \"Val\", \"DataType\": \"VARCHAR(50)\", \"Nullable\": true}]}";
        if (alsoDeclared != null)
            declared += ", {\"Name\": \"" + alsoDeclared + "\", \"Columns\": [{\"Name\": \"Id\", \"DataType\": \"INT\", \"Nullable\": false}]}";
        return "[" + declared + "]";
    }

    // The comment a rebuild gives its working copy: what tells a copy it left from a table of the user's own.
    private static string WorkingCopyComment(string table) => $"SchemaSmith rebuild working copy of {table}";

    // The live table with two rows and the marker, and a table under the shadow's name (a row of its own, so a copy that
    // took anything from it shows): by default the copy a stopped rebuild left, carrying its comment.
    private void LiveTableAndStrandedShadow(IDbCommand cmd, string table, string? shadowComment = "")
    {
        var comment = shadowComment == "" ? WorkingCopyComment(table) : shadowComment;
        Exec(cmd, $@"
CREATE TABLE `{table}` (`Id` INT NOT NULL PRIMARY KEY, `Val` VARCHAR(50) NULL, KEY `{MarkerIndex}` (`Val`));
INSERT INTO `{table}` (`Id`, `Val`) VALUES (1, 'one'), (2, 'two');
CREATE TABLE `{table}_SchemaSmithRebuild` (`Id` INT NOT NULL PRIMARY KEY){(comment == null ? "" : $" COMMENT='{comment}'")};
INSERT INTO `{table}_SchemaSmithRebuild` (`Id`) VALUES (99);");
    }

    private string TableComment(IDbCommand cmd, string table) => Strings(cmd,
        $"SELECT TABLE_COMMENT FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = '{_mainDb}' AND TABLE_NAME = '{table}'").Single();

    [Test]
    public void Rebuild_ShadowStrandedBeforeTheSwap_IsDropped_AndTheRebuildCompletes()
    {
        // What a deploy stopped mid-rebuild (Ctrl-C ends its session) leaves on this engine, where DDL cannot be rolled
        // back. The swap never happened, so the live table is the one in use and the shadow holds nothing it does not.
        var table = $"RbStrand_{Uid()}";
        using var conn = OpenMainDb();
        using var cmd = conn.CreateCommand();

        try
        {
            LiveTableAndStrandedShadow(cmd, table);
            ClearStatusLog(cmd);

            Rebuild(cmd, TwoColumnJson(table), table);

            Assert.That(MarkerIndexCount(cmd, table), Is.EqualTo(0),
                "The rebuild must have run: the marker index survives only on the original table object.");
            Assert.That(Strings(cmd, $"SELECT CONCAT(`Id`, ':', COALESCE(`Val`, '<null>')) FROM `{table}` ORDER BY `Id`"),
                Is.EqualTo(new List<string> { "1:one", "2:two" }),
                "The live table's rows must come through whole, and nothing from the stranded copy (its row 99) with them.");
            Assert.That(TableCount(cmd, $"{table}_SchemaSmithRebuild"), Is.EqualTo(0),
                "Neither the stranded copy nor this run's shadow may be left behind.");
            Assert.That(TableCount(cmd, $"{table}_SchemaSmithOld"), Is.EqualTo(0),
                "The renamed-out original must not survive the swap.");

            var log = StatusLog(cmd);
            Assert.That(log, Does.Contain($"Dropping `{_mainDb}`.`{table}_SchemaSmithRebuild`, left by an interrupted rebuild"),
                $"The run must say what it dropped and why. Log: {log}");
            Assert.That(log, Does.Not.Contain("WARNING"),
                $"Healing the leftover is information, not a warning: it must not turn the run into exit 1. Log: {log}");
            Assert.That(AuditCount(cmd, $"{table}_SchemaSmithRebuild", "dropped"), Is.EqualTo(1),
                "The drop must be in the run's audit, so the deployment summary counts the table it removed.");
            Assert.That(AuditCount(cmd, table, "rebuilt"), Is.EqualTo(1), "And the rebuild itself is audited as usual.");
        }
        finally
        {
            Exec(cmd, $"DROP TABLE IF EXISTS `{table}`, `{table}_SchemaSmithRebuild`, `{table}_SchemaSmithOld`");
            ClearStatusLog(cmd);
            conn.Close();
        }
    }

    // The comment holds the table's name as the package spelled it then. Where the server folds names, a package that has
    // since respelled the table still names the same one; where it does not, the comment is another table's.
    [Test]
    public void Rebuild_ShadowMarkedInAnotherCase_IsThisTables_OnlyWhereTheServerFoldsNames()
    {
        var table = $"RbStrandCase_{Uid()}";
        using var conn = OpenMainDb();
        using var cmd = conn.CreateCommand();

        try
        {
            var foldsNames = Int(cmd, "SELECT @@lower_case_table_names") > 0;
            LiveTableAndStrandedShadow(cmd, table, WorkingCopyComment(table.ToUpperInvariant()));
            ClearStatusLog(cmd);

            if (foldsNames) Rebuild(cmd, TwoColumnJson(table), table);
            else Assert.Throws<MySqlException>(() => Rebuild(cmd, TwoColumnJson(table), table));

            var log = StatusLog(cmd);
            Assert.That(log, Does.Contain(foldsNames ? "left by an interrupted rebuild" : "does not carry the comment a rebuild gives its working copy of this table"), log);
            Assert.That(TableCount(cmd, $"{table}_SchemaSmithRebuild"), Is.EqualTo(foldsNames ? 0 : 1), log);
        }
        finally
        {
            Exec(cmd, $"DROP TABLE IF EXISTS `{table}`, `{table}_SchemaSmithRebuild`, `{table}_SchemaSmithOld`");
            ClearStatusLog(cmd);
            conn.Close();
        }
    }

    [Test]
    public void Rebuild_WhatIf_WithAShadowStrandedBeforeTheSwap_DropsNothing_AndSaysItWould()
    {
        var table = $"RbStrandWi_{Uid()}";
        using var conn = OpenMainDb();
        using var cmd = conn.CreateCommand();

        try
        {
            LiveTableAndStrandedShadow(cmd, table);
            ClearStatusLog(cmd);

            Rebuild(cmd, TwoColumnJson(table), table, whatIf: true);

            Assert.That(Int(cmd, $"SELECT COUNT(*) FROM `{table}_SchemaSmithRebuild` WHERE `Id` = 99"), Is.EqualTo(1),
                "A preview must not drop the stranded copy.");
            Assert.That(MarkerIndexCount(cmd, table), Is.EqualTo(1), "Nor touch the live table.");
            var log = StatusLog(cmd);
            Assert.That(log, Does.Contain($"Would drop `{_mainDb}`.`{table}_SchemaSmithRebuild`"),
                $"The preview must say the leftover would be dropped. Log: {log}");
            Assert.That(AuditCount(cmd, $"{table}_SchemaSmithRebuild", "wouldDrop"), Is.EqualTo(1),
                "The preview's manifest must list the drop, so a drift check reports it.");
            Assert.That(AuditCount(cmd, table, "wouldRebuild"), Is.EqualTo(1), "And the rebuild it would then run.");
            Assert.That(AuditCount(cmd, $"{table}_SchemaSmithRebuild", "dropped"), Is.EqualTo(0),
                "A preview must never be recorded as work that happened.");
        }
        finally
        {
            Exec(cmd, $"DROP TABLE IF EXISTS `{table}`, `{table}_SchemaSmithRebuild`, `{table}_SchemaSmithOld`");
            ClearStatusLog(cmd);
            conn.Close();
        }
    }

    [TestCase("parkedOld")]
    [TestCase("declared")]
    [TestCase("referenced")]
    [TestCase("unmarked")]
    [TestCase("markedForAnother")]
    [TestCase("commented")]
    public void Rebuild_StrandedShadowThatMayNotBeSchemaSmiths_IsStillRefused(string why)
    {
        // Only a copy carrying the comment a rebuild of this table gives it, alone beside its live table, is dropped.
        // Beside a parked old table the state is not a stop before the swap; a name the package declares is the user's
        // table; a table another one references was not built by a rebuild; a table without the comment, or with the
        // comment of another table's rebuild, or a comment of its own, is the user's (or a copy from a release that did not
        // mark it). Each keeps the refusal, and the table is left exactly as found.
        var table = $"RbStrandNo_{Uid()}";
        var child = $"{table}_child";
        using var conn = OpenMainDb();
        using var cmd = conn.CreateCommand();

        try
        {
            var shadowComment = why switch
            {
                "unmarked" => null,
                "markedForAnother" => WorkingCopyComment(table + "x"),
                "commented" => "Orders awaiting a rebuild of the warehouse feed",
                _ => "",
            };
            LiveTableAndStrandedShadow(cmd, table, shadowComment);
            if (why == "parkedOld") Exec(cmd, $"CREATE TABLE `{table}_SchemaSmithOld` (`Id` INT NOT NULL)");
            if (why == "referenced")
                Exec(cmd, $"CREATE TABLE `{child}` (`Pid` INT NULL, CONSTRAINT `fk_{Uid()}` FOREIGN KEY (`Pid`) REFERENCES `{table}_SchemaSmithRebuild` (`Id`))");
            ClearStatusLog(cmd);

            var json = TwoColumnJson(table, why == "declared" ? $"{table}_SchemaSmithRebuild" : null);
            var ex = Assert.Throws<MySqlException>(() => Rebuild(cmd, json, table));

            Assert.That(ex, Is.Not.Null);
            Assert.That(ex!.Message, Does.Contain(table), $"The refusal must name the table. Got: '{ex.Message}'.");
            var log = StatusLog(cmd);
            Assert.That(log, Does.Contain("already in use"), $"The log must say what is in the way. Log: {log}");
            var reason = why switch
            {
                "parkedOld" => "a rebuild stopped after its swap parked the table as it was",
                "declared" => "is a table the package declares",
                "referenced" => "a foreign key references",
                _ => "does not carry the comment a rebuild gives its working copy of this table",
            };
            Assert.That(log, Does.Contain(reason), $"And why it is in the way ({why}). Log: {log}");
            Assert.That(Int(cmd, $"SELECT COUNT(*) FROM `{table}_SchemaSmithRebuild` WHERE `Id` = 99"), Is.EqualTo(1),
                $"The leftover must be left exactly as found ({why}).");
            Assert.That(MarkerIndexCount(cmd, table), Is.EqualTo(1), "And the live table untouched.");
            Assert.That(AuditCount(cmd, $"{table}_SchemaSmithRebuild", "dropped"), Is.EqualTo(0), "Nothing recorded as dropped.");
        }
        finally
        {
            Exec(cmd, $"DROP TABLE IF EXISTS `{child}`");
            Exec(cmd, $"DROP TABLE IF EXISTS `{table}`, `{table}_SchemaSmithRebuild`, `{table}_SchemaSmithOld`");
            ClearStatusLog(cmd);
            conn.Close();
        }
    }

    [Test]
    public void Rebuild_TheCopyAStoppedRebuildLeaves_IsDroppedByTheNext()
    {
        // End to end: a rebuild whose copy fails (a declared NOT NULL column over a stored NULL) stops after creating its
        // working copy. That copy, not one this test built, must be what the next rebuild recognises and drops.
        var table = $"RbStop_{Uid()}";
        using var conn = OpenMainDb();
        using var cmd = conn.CreateCommand();

        try
        {
            Exec(cmd, $@"
CREATE TABLE `{table}` (`Id` INT NOT NULL PRIMARY KEY, `Val` VARCHAR(50) NULL, KEY `{MarkerIndex}` (`Val`));
INSERT INTO `{table}` (`Id`, `Val`) VALUES (1, 'one'), (2, NULL);");
            var notNull = "[{\"Name\": \"" + table + "\", \"Columns\": [{\"Name\": \"Val\", \"DataType\": \"VARCHAR(50)\", \"Nullable\": false}, "
                          + "{\"Name\": \"Id\", \"DataType\": \"INT\", \"Nullable\": false}]}]";
            Assert.Throws<MySqlException>(() => Rebuild(cmd, notNull, table));
            Assert.That(TableCount(cmd, $"{table}_SchemaSmithRebuild"), Is.EqualTo(1),
                "The failed copy must leave its working copy, or this test is not testing a stopped rebuild.");
            ClearStatusLog(cmd);

            try
            {
                Rebuild(cmd, TwoColumnJson(table), table);
            }
            catch (MySqlException e)
            {
                Assert.Fail($"The next rebuild refused the copy the stopped one left: {e.Message} The copy's comment is "
                            + $"'{TableComment(cmd, $"{table}_SchemaSmithRebuild")}'; a parked copy exists: "
                            + $"{TableCount(cmd, $"{table}_SchemaSmithOld") == 1}. Log: {StatusLog(cmd)}");
            }

            Assert.That(TableCount(cmd, $"{table}_SchemaSmithRebuild"), Is.EqualTo(0), "The next rebuild must drop the copy.");
            Assert.That(MarkerIndexCount(cmd, table), Is.EqualTo(0), "And complete.");
            Assert.That(Strings(cmd, $"SELECT CONCAT(`Id`, ':', COALESCE(`Val`, '<null>')) FROM `{table}` ORDER BY `Id`"),
                Is.EqualTo(new List<string> { "1:one", "2:<null>" }), "With the rows whole.");
        }
        finally
        {
            Exec(cmd, $"DROP TABLE IF EXISTS `{table}`, `{table}_SchemaSmithRebuild`, `{table}_SchemaSmithOld`");
            ClearStatusLog(cmd);
            conn.Close();
        }
    }

    [Test]
    public void Rebuild_StoppedAfterTheSwap_LeavesTheParkedCopyMarkedAsSuch()
    {
        // A stop after the swap. The rebuild audits the inbound foreign key it is about to drop just after the swap, and
        // that is its first audit row, so a trigger that refuses this session's audit rows stops it there on any server load.
        var table = $"RbPark_{Uid()}";
        using var conn = OpenMainDb();
        using var cmd = conn.CreateCommand();

        try
        {
            Exec(cmd, $@"
CREATE TABLE `{table}` (`Id` INT NOT NULL PRIMARY KEY, `Val` VARCHAR(50) NULL);
INSERT INTO `{table}` (`Id`, `Val`) VALUES (1, 'one'), (2, 'two');
CREATE TABLE `{table}_c` (`Id` INT NOT NULL PRIMARY KEY, CONSTRAINT `fk_{table}` FOREIGN KEY (`Id`) REFERENCES `{table}` (`Id`));");
            var json = "[{\"Name\": \"" + table + "\", \"Columns\": [{\"Name\": \"Id\", \"DataType\": \"INT\", \"Nullable\": false}, "
                       + "{\"Name\": \"Val\", \"DataType\": \"VARCHAR(50)\", \"Nullable\": true}], "
                       + "\"Indexes\": [{\"Name\": \"PRIMARY\", \"PrimaryKey\": true, \"Unique\": true, \"IndexColumns\": \"Id\"}]}]";
            cmd.CommandText = $"CALL SchemaSmith_ParseTableJson({Lit(_mainDb)}, {Lit(json)})";
            cmd.ExecuteNonQuery();
            Exec(cmd, $@"
CREATE TRIGGER `tr_{table}` BEFORE INSERT ON SchemaSmith_ChangeAudit FOR EACH ROW
IF NEW.SessionId = {Long(cmd, "SELECT CONNECTION_ID()")} THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'stopped at the audit write'; END IF");

            cmd.CommandText = $"CALL SchemaSmith_RebuildTable({Lit(_mainDb)}, {Lit(table)}, 0)";
            var ex = Assert.Throws<MySqlException>(() => cmd.ExecuteNonQuery());

            Assert.That(ex!.Message, Does.Contain("stopped at the audit write"), "The stop must be the audit write after the swap.");
            Assert.That(TableCount(cmd, $"{table}_SchemaSmithOld"), Is.EqualTo(1), "The swap must have parked the original.");
            Assert.That(TableComment(cmd, $"{table}_SchemaSmithOld"), Is.EqualTo($"SchemaSmith rebuild parked copy of {table}"),
                "The parked copy must carry the mark.");
            Assert.That(Strings(cmd, $"SELECT CONCAT(`Id`, ':', `Val`) FROM `{table}` ORDER BY `Id`"),
                Is.EqualTo(new List<string> { "1:one", "2:two" }), "And the live table is complete.");
        }
        finally
        {
            Exec(cmd, $"DROP TRIGGER IF EXISTS `tr_{table}`");
            Exec(cmd, $"DROP TABLE IF EXISTS `{table}_c`, `{table}`, `{table}_SchemaSmithRebuild`, `{table}_SchemaSmithOld`");
            Exec(cmd, $"DELETE FROM SchemaSmith_RebuildSetAsideForeignKeys WHERE ParentTable = '{table}'");
            ClearStatusLog(cmd);
            conn.Close();
        }
    }

    [TestCase(null)]
    [TestCase("Orders, one row each")]
    public void Rebuild_LeavesTheTableWithItsDeclaredComment(string? declared)
    {
        // The working copy's comment marks it only until the swap: the rebuilt table carries the comment the package
        // declares (none when it declares none), so a user never sees the mark.
        var table = $"RbCmt_{Uid()}";
        using var conn = OpenMainDb();
        using var cmd = conn.CreateCommand();

        try
        {
            Exec(cmd, $@"
CREATE TABLE `{table}` (`Id` INT NOT NULL PRIMARY KEY, `Val` VARCHAR(50) NULL, KEY `{MarkerIndex}` (`Val`)) COMMENT='before';
INSERT INTO `{table}` (`Id`, `Val`) VALUES (1, 'one');");
            var json = "[{\"Name\": \"" + table + "\"" + (declared == null ? "" : ", \"Comment\": \"" + declared + "\"")
                       + ", \"Columns\": [{\"Name\": \"Id\", \"DataType\": \"INT\", \"Nullable\": false}, "
                       + "{\"Name\": \"Val\", \"DataType\": \"VARCHAR(50)\", \"Nullable\": true}]}]";

            Rebuild(cmd, json, table);

            Assert.That(MarkerIndexCount(cmd, table), Is.EqualTo(0), "The rebuild must have run.");
            Assert.That(TableComment(cmd, table), Is.EqualTo(declared ?? ""),
                "The rebuilt table must carry the declared comment, not the working copy's.");
        }
        finally
        {
            Exec(cmd, $"DROP TABLE IF EXISTS `{table}`, `{table}_SchemaSmithRebuild`, `{table}_SchemaSmithOld`");
            ClearStatusLog(cmd);
            conn.Close();
        }
    }

    // ---- WhatIf -------------------------------------------------------------

    [Test]
    public void Rebuild_WhatIf_ChangesNothing_AndEmitsWouldRebuild()
    {
        var table = $"RbWhatIf_{Uid()}";
        using var conn = OpenMainDb();
        using var cmd = conn.CreateCommand();

        try
        {
            Exec(cmd, $@"
CREATE TABLE `{table}` (`Id` INT NOT NULL, `Val` VARCHAR(50) NULL, KEY `{MarkerIndex}` (`Val`));
INSERT INTO `{table}` (`Id`, `Val`) VALUES (1, 'one'), (2, 'two');");

            // Declares a change (a reordered, extended column set) so the preview has something real to
            // describe -- a WhatIf over a table that already matches would leave nothing to change anyway.
            var json = $$"""
                [{
                    "Name": "{{table}}",
                    "Columns": [
                        {"Name": "Val", "DataType": "VARCHAR(50)", "Nullable": true},
                        {"Name": "Id", "DataType": "INT", "Nullable": false},
                        {"Name": "Added", "DataType": "INT", "Nullable": true}
                    ]
                }]
                """;
            Rebuild(cmd, json, table, whatIf: true);

            Assert.That(MarkerIndexCount(cmd, table), Is.EqualTo(1),
                "WhatIf must not replace the table. The marker index only survives on the original object.");
            Assert.That(DeployedOrder(cmd, table), Is.EqualTo(new List<string> { "Id", "Val" }),
                "WhatIf must not add the declared column or reorder the deployed ones -- the shape must be "
                + "exactly what it was. This is what makes the preview safe to run against production.");
            Assert.That(Int(cmd, $"SELECT COUNT(*) FROM `{table}`"), Is.EqualTo(2),
                "WhatIf must not move any rows.");
            Assert.That(TableCount(cmd, $"{table}_SchemaSmithRebuild"), Is.EqualTo(0),
                "WhatIf must not create the shadow table.");

            Assert.That(AuditCount(cmd, table, "wouldRebuild"), Is.EqualTo(1),
                "The preview has to be visible in the run manifest, or a WhatIf report cannot show that a "
                + "rebuild was going to happen at all.");
            Assert.That(AuditCount(cmd, table, "rebuilt"), Is.EqualTo(0),
                "A preview must never be recorded as work that happened.");
        }
        finally
        {
            Exec(cmd, $"DROP TABLE IF EXISTS `{table}`, `{table}_SchemaSmithRebuild`, `{table}_SchemaSmithOld`");
            conn.Close();
        }
    }

    // ---- grants survive --------------------------------------------------------

    private List<string> GrantsFor(IDbCommand cmd, string table, string user) => Strings(cmd, $@"
SELECT PRIVILEGE_TYPE FROM INFORMATION_SCHEMA.TABLE_PRIVILEGES
 WHERE TABLE_SCHEMA = '{_mainDb}' AND TABLE_NAME = '{table}' AND GRANTEE = '''{user}''@''%'''
UNION ALL
SELECT CONCAT(PRIVILEGE_TYPE, ' (', COLUMN_NAME, ')') FROM INFORMATION_SCHEMA.COLUMN_PRIVILEGES
 WHERE TABLE_SCHEMA = '{_mainDb}' AND TABLE_NAME = '{table}' AND GRANTEE = '''{user}''@''%'''
ORDER BY 1");

    // MySQL and MariaDB key a table or column grant by name, not by the table object, so the rename swap leaves it
    // on the replacement with no help. This pins that: a rebuild that dropped and re-created under the same name
    // would also pass, which is the point -- what the user keeps is the grant.
    [Test]
    public void Rebuild_KeepsTableAndColumnGrants()
    {
        var table = $"RbGrants_{Uid()}";
        var user = $"rb_perm_{Uid()}";
        using var conn = OpenMainDb();
        using var cmd = conn.CreateCommand();
        try
        {
            Exec(cmd, $"CREATE USER '{user}'@'%' IDENTIFIED BY 'Rb-perm-pw1!'");
            Exec(cmd, $@"
CREATE TABLE `{table}` (`Id` INT NOT NULL, `Val` VARCHAR(50) NULL, PRIMARY KEY (`Id`));
INSERT INTO `{table}` (`Id`, `Val`) VALUES (1, 'one');");
            Exec(cmd, $"GRANT SELECT ON `{_mainDb}`.`{table}` TO '{user}'@'%'");
            Exec(cmd, $"GRANT UPDATE (`Val`) ON `{_mainDb}`.`{table}` TO '{user}'@'%'");
            var before = GrantsFor(cmd, table, user);
            Assert.That(before, Is.EqualTo(new List<string> { "SELECT", "UPDATE (Val)" }),
                "setup: both grants must be on the table before the rebuild, or the comparison below is vacuous");

            var json = $$"""
                [{
                    "Name": "{{table}}",
                    "Columns": [
                        {"Name": "Id", "DataType": "INT", "Nullable": false},
                        {"Name": "Val", "DataType": "VARCHAR(50)", "Nullable": true}
                    ]
                }]
                """;
            Rebuild(cmd, json, table);

            Assert.That(AuditCount(cmd, table, "rebuilt"), Is.EqualTo(1),
                "The table must actually have been rebuilt, or the grant assertion below proves nothing.");
            Assert.That(GrantsFor(cmd, table, user), Is.EqualTo(before),
                "The table and column grants must still be on the replacement after the swap.");
        }
        finally
        {
            try
            {
                Exec(cmd, $"DROP USER IF EXISTS '{user}'@'%'");
                Exec(cmd, $"DROP TABLE IF EXISTS `{table}`");
            }
            catch (MySqlException) { /* best-effort cleanup must not mask a test result */ }
        }
    }
}
