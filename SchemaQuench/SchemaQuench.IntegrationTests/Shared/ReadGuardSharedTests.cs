// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MySqlConnector;
using NUnit.Framework;
using Schema.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// MySQL and MariaDB. The helpers that read the catalog with the installer's rights answer only for the database they are
/// installed in, whoever calls them: through them an account holding EXECUTE read definitions, column lists and grants in
/// databases it could not read itself. A drift helper database's helpers run with the drift account's own rights instead,
/// so a drift check there sees what that account sees and nothing more, and a declared table it cannot be shown to read
/// in full is refused by name.
/// </summary>
[NonParallelizable]
public abstract class ReadGuardSharedTests : ObjectScriptDeployFixture
{
    private const string Reader = "ss_read_guard", ReaderPassword = "Read-Guard-2026x";
    private const string DriftAccount = "ss_drift_guard", DriftPassword = "Drift-Guard-2026x";
    private const string Seen = "rg_seen", Hidden = "rg_hidden";
    private string _other = "", _helper = "";
    private ServerGlobalGuard _trustFunctionCreators;

    [SetUp]
    public void ATargetAnotherDatabaseAndTwoAccounts()
    {
        MySqlConnection.ClearAllPools();
        _other = $"rg_other_{Guid.NewGuid():N}"[..20];
        _helper = $"rg_helper_{Guid.NewGuid():N}"[..21];
        Exec($"DROP USER IF EXISTS '{Reader}'@'%'");
        Exec($"DROP USER IF EXISTS '{DriftAccount}'@'%'");
        Exec($"CREATE DATABASE `{_other}`; CREATE TABLE `{_other}`.`secret` (id INT PRIMARY KEY, card VARCHAR(19))");
        Exec($"CREATE DATABASE `{_helper}`");
        // With binary logging on, an account without SUPER creates routines only under this setting (the install rights).
        _trustFunctionCreators = ServerGlobalGuard.Set(Platform, MainConnectionString, "log_bin_trust_function_creators", 1);
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Seen}`, `{MainDb}`.`{Hidden}`");
        WritePackage("");
        WriteFile("Tables", $"{Seen}.json", $$"""{ "Name": "{{Seen}}", "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false } ] }""");
        WriteFile("Tables", $"{Hidden}.json", $$"""{ "Name": "{{Hidden}}", "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false } ] }""");
        Deploy();
        Exec($"CREATE USER '{Reader}'@'%' IDENTIFIED BY '{ReaderPassword}'; GRANT SELECT, EXECUTE ON `{MainDb}`.* TO '{Reader}'@'%'");
        // The drift account owns its helper database and reads the target's state; on the target's tables it holds what each
        // test grants it.
        Exec($"CREATE USER '{DriftAccount}'@'%' IDENTIFIED BY '{DriftPassword}'; GRANT ALL ON `{_helper}`.* TO '{DriftAccount}'@'%'");
        foreach (var table in new[] { "KindleStamp", "ScriptStamp", "CompletedMigrationScripts", "ProductOwnership", "ExpressionMap" })
            Exec($"GRANT SELECT ON `{MainDb}`.`SchemaSmith_{table}` TO '{DriftAccount}'@'%'");
    }

    [TearDown]
    public void DropThem()
    {
        _trustFunctionCreators?.Dispose();
        MySqlConnection.ClearAllPools();
        Exec($"DROP DATABASE IF EXISTS `{_other}`");
        Exec($"DROP DATABASE IF EXISTS `{_helper}`");
        Exec($"DROP USER IF EXISTS '{Reader}'@'%'");
        Exec($"DROP USER IF EXISTS '{DriftAccount}'@'%'");
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Seen}`, `{MainDb}`.`{Hidden}`");
    }

    private string CallAs(string user, string password, string sql)
    {
        var builder = new MySqlConnectionStringBuilder(MainConnectionString) { Database = MainDb, Pooling = false };
        if (user != null) { builder.UserID = user; builder.Password = password; }
        using var connection = new MySqlConnection(builder.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        try
        {
            using var reader = command.ExecuteReader();
            var rows = new List<string>();
            do { while (reader.Read()) rows.Add(Convert.ToString(reader.GetValue(0))); } while (reader.NextResult());
            return "ok: " + string.Join(" | ", rows);
        }
        catch (MySqlException e)
        {
            return "refused: " + e.Message;
        }
    }

    // The same answer for the installer and for anyone else: the routine decides by the database, not by who asks.
    [TestCase(null)]
    [TestCase(Reader)]
    public void AHelperReadingWithTheInstallersRights_AnswersOnlyForItsOwnDatabase(string user)
    {
        var password = user == null ? null : ReaderPassword;
        Assert.Multiple(() =>
        {
            foreach (var call in new[] { $"CALL SchemaSmith_GenerateTableJSON('{_other}', 'secret')", $"CALL SchemaSmith_SnapshotCatalogColumns('{_other}')",
                         $"CALL SchemaSmith_TableDataDirectory('{_other}', 'secret', @p)" })
                Assert.That(CallAs(user, password, call), Does.StartWith("refused: ").And.Contain("read only that database"), call);
            Assert.That(CallAs(user, password, $"CALL SchemaSmith_GenerateTableJSON('{MainDb}', '{Seen}')"), Does.StartWith("ok: ").And.Contain(Seen),
                "its own database still answers");
            Assert.That(CallAs(user, password, $"CALL SchemaSmith_BaseTableExists('{_other}', 'secret', @e); SELECT @e"), Is.EqualTo("ok: 1"),
                "BaseTableExists answers for another database: a foreign key's child may live in one");
        });
    }

    // A routine reading with the installer's rights must leave nothing of another database with its caller, on an error path
    // too. The relevance check reads InnoDB's foreign-key dictionary into a working table in the caller's session; a caller
    // who makes it fail part-way (its own working tables, one missing a column) must not find that table afterwards holding
    // keys of a database it cannot read.
    [Test]
    public void AHelperMadeToFailPartWay_LeavesTheCallerNoKeysOfAnotherDatabase()
    {
        Exec($"CREATE TABLE `{_other}`.`parent` (id INT PRIMARY KEY); CREATE TABLE `{_other}`.`child` (id INT PRIMARY KEY, p INT, CONSTRAINT fk_secret FOREIGN KEY (p) REFERENCES `{_other}`.`parent` (id))");
        Exec($"GRANT CREATE TEMPORARY TABLES ON `{MainDb}`.* TO '{Reader}'@'%'");
        var builder = new MySqlConnectionStringBuilder(MainConnectionString) { Database = MainDb, Pooling = false, UserID = Reader, Password = ReaderPassword };
        using var connection = new MySqlConnection(builder.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SET @ss_skip_scope_product = 'p', @ss_skip_scope_db = '{MainDb}'; "
                              + "CREATE TEMPORARY TABLE _SchemaSmith_Tables (TableName VARCHAR(100) PRIMARY KEY, OldName VARCHAR(100)) DEFAULT CHARSET=utf8mb4; "
                              + "CREATE TEMPORARY TABLE _SchemaSmith_SkipCandidates (TABLE_NAME VARCHAR(128) PRIMARY KEY) DEFAULT CHARSET=utf8mb4; "
                              + "INSERT INTO _SchemaSmith_SkipCandidates VALUES ('x')";
        command.ExecuteNonQuery();
        command.CommandText = $"CALL SchemaSmith_FirstRelevantSkip('{MainDb}', @s)";
        var failed = false;
        try { command.ExecuteNonQuery(); }
        catch (MySqlException) { failed = true; }
        string left;
        command.CommandText = $"SELECT COUNT(*) FROM _SchemaSmith_SkipFkDict WHERE ForName LIKE '{_other.ToLowerInvariant()}/%' OR RefName LIKE '{_other.ToLowerInvariant()}/%'";
        try { left = Convert.ToString(command.ExecuteScalar()); }
        catch (MySqlException e) when (e.Number == 1146) { left = "no table"; }

        Assert.Multiple(() =>
        {
            Assert.That(failed, Is.True, "setup: the routine did not fail part-way");
            Assert.That(left, Is.EqualTo("no table"), "the routine left its copy of the foreign-key dictionary with the caller, read with the installer's rights");
        });
    }

    private Dictionary<string, string> AsTheDriftAccount() => new()
    {
        ["Target:DriftHelperDatabase"] = _helper, ["Target:User"] = DriftAccount, ["Target:Password"] = DriftPassword,
    };

    private void TheTargetHasNoHelpersToCountWith() => Exec($"DROP FUNCTION IF EXISTS `{MainDb}`.SchemaSmith_TableColumnCount");

    // The target has no helpers to count with, so the drift account must be shown, from its grants, to read every declared
    // table in full: a right on one table proves that table, and the other is refused by name.
    [Test]
    public void Tier2_ATableTheDriftAccountCannotBeShownToRead_IsRefusedByName_AndADatabaseGrantClearsIt()
    {
        Exec($"GRANT SELECT ON `{MainDb}`.`{Seen}` TO '{DriftAccount}'@'%'");
        TheTargetHasNoHelpersToCountWith();
        try
        {
            var refused = RunDrift(settings: AsTheDriftAccount());
            Exec($"GRANT SELECT ON `{MainDb}`.* TO '{DriftAccount}'@'%'");
            var clean = RunDrift(settings: AsTheDriftAccount());

            Assert.Multiple(() =>
            {
                Assert.That(refused.ExitCode, Is.EqualTo(2), refused.Describe());
                Assert.That(refused.Log, Has.Some.Contains($"Drift could not check {MainDb}").And.Contain(Hidden).And.Not.Contain($"{Seen},"), refused.Describe());
                Assert.That(clean.ExitCode, Is.EqualTo(0), clean.Describe());
            });
        }
        finally
        {
            Deploy();
        }
    }

    // A helper database an admin kindled is used with the drift account's own rights, not the admin's: the hidden table is
    // still refused, not read through the installer.
    [Test]
    public void Tier2_AHelperDatabaseAnAdminKindled_GivesTheDriftAccountOnlyItsOwnRights()
    {
        Exec($"GRANT SELECT ON `{MainDb}`.`{Seen}` TO '{DriftAccount}'@'%'");
        TheTargetHasNoHelpersToCountWith();
        try
        {
            var byAdmin = RunDrift(settings: new Dictionary<string, string> { ["Target:DriftHelperDatabase"] = _helper });
            var byDriftAccount = RunDrift(settings: AsTheDriftAccount());

            Assert.Multiple(() =>
            {
                Assert.That(byAdmin.ExitCode, Is.EqualTo(0), "setup: the admin's own check is clean; " + byAdmin.Describe());
                Assert.That(Count($"SELECT COUNT(*) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = '{_helper}' AND SECURITY_TYPE = 'DEFINER'"), Is.Zero,
                    "every routine in a drift helper database runs with the caller's rights");
                Assert.That(byDriftAccount.ExitCode, Is.EqualTo(2), byDriftAccount.Describe());
                Assert.That(byDriftAccount.Log, Has.Some.Contains(Hidden), byDriftAccount.Describe());
            });
        }
        finally
        {
            Deploy();
        }
    }

    // With the target's own helpers there to count, a column hidden from the drift account is named the way a deploy names it.
    [Test]
    public void Tier2_WithTheTargetsHelpers_ACountShowsWhatTheDriftAccountCannotSee()
    {
        Exec($"GRANT SELECT ON `{MainDb}`.`{Seen}` TO '{DriftAccount}'@'%'; GRANT EXECUTE ON `{MainDb}`.* TO '{DriftAccount}'@'%'");

        var run = RunDrift(settings: AsTheDriftAccount());

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
            Assert.That(run.Log, Has.Some.Contains(Hidden).And.Some.Contains("holds no privilege"), run.Describe());
        });
    }

    // Limited to some tables, the check covers those and no others: the hidden table is refused by name when it is asked for,
    // with the target's helpers to count or without, and does not stop a run that asks only for the one the account reads.
    [TestCase(true)]
    [TestCase(false)]
    public void Tier2_ARunLimitedToSomeTables_IsRefusedOnlyForAHiddenOneItNames(bool targetHasHelpers)
    {
        Exec($"GRANT SELECT ON `{MainDb}`.`{Seen}` TO '{DriftAccount}'@'%'; GRANT SELECT (id) ON `{MainDb}`.`{Hidden}` TO '{DriftAccount}'@'%'; GRANT EXECUTE ON `{MainDb}`.* TO '{DriftAccount}'@'%'");
        Exec($"ALTER TABLE `{MainDb}`.`{Hidden}` ADD COLUMN by_hand INT");
        if (!targetHasHelpers) TheTargetHasNoHelpersToCountWith();
        try
        {
            var hidden = RunDrift(settings: new Dictionary<string, string>(AsTheDriftAccount()) { ["Target:Tables:0"] = Hidden });
            var seen = RunDrift(settings: new Dictionary<string, string>(AsTheDriftAccount()) { ["Target:Tables:0"] = Seen });

            Assert.Multiple(() =>
            {
                Assert.That(hidden.ExitCode, Is.EqualTo(2), hidden.Describe());
                Assert.That(hidden.Log, Has.Some.Contains(Hidden).And.Some.Contains(targetHasHelpers ? "only some of the columns" : "cannot be shown to read"), hidden.Describe());
                Assert.That(seen.ExitCode, Is.EqualTo(0), seen.Describe());
            });
        }
        finally
        {
            if (!targetHasHelpers) Deploy();
        }
    }

    // A declared tablespace is read from InnoDB's catalog, which needs PROCESS; without it, SHOW CREATE TABLE shows it with a
    // table right. So a drift account that can read the table has its tablespace checked: no stop, and a matching target
    // is clean (it had stopped the target as one that could not be checked).
    [Test]
    public void Tier2_ADeclaredTablespace_IsCheckedWithoutProcess_ThroughShowCreateTable()
    {
        if (Platform != Schema.Domain.Platform.MySQL) Assert.Ignore("MariaDB has no general tablespaces.");
        var tablespace = $"rg_ts_{Guid.NewGuid():N}"[..14];
        Exec($"CREATE TABLESPACE `{tablespace}` ADD DATAFILE '{tablespace}.ibd' ENGINE=InnoDB");
        try
        {
            WriteFile("Tables", $"{Seen}.json", $$"""{ "Name": "{{Seen}}", "Tablespace": "{{tablespace}}", "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false } ] }""");
            // Created in the tablespace: a deploy refuses to move an existing table between tablespaces.
            Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Seen}`");
            Deploy();
            Exec($"GRANT SELECT, EXECUTE ON `{MainDb}`.* TO '{DriftAccount}'@'%'");

            var run = RunDrift(settings: AsTheDriftAccount());

            Assert.Multiple(() =>
            {
                Assert.That(run.ExitCode, Is.EqualTo(0), run.Describe());
                Assert.That(run.Log, Has.None.Contains($"Could not check the tablespace of {Seen}").And.None.Contains($"The tablespace of {Seen} could not be read"),
                    "the tablespace was not read through SHOW CREATE TABLE");
            });
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Seen}`");
            Exec($"DROP TABLESPACE `{tablespace}`");
        }
    }
}
