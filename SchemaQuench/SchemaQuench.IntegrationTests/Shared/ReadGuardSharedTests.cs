// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MySqlConnector;
using NUnit.Framework;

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
    private object _trustFunctionCreators;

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
        _trustFunctionCreators = Scalar("SELECT @@GLOBAL.log_bin_trust_function_creators");
        Exec("SET GLOBAL log_bin_trust_function_creators = 1");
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
        MySqlConnection.ClearAllPools();
        Exec($"DROP DATABASE IF EXISTS `{_other}`");
        Exec($"DROP DATABASE IF EXISTS `{_helper}`");
        Exec($"DROP USER IF EXISTS '{Reader}'@'%'");
        Exec($"DROP USER IF EXISTS '{DriftAccount}'@'%'");
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Seen}`, `{MainDb}`.`{Hidden}`");
        Exec($"SET GLOBAL log_bin_trust_function_creators = {Convert.ToInt32(_trustFunctionCreators)}");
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

    // MySQL: the tablespace a table declares is read from the InnoDB catalog, which needs PROCESS. A drift account without
    // it cannot read the attribute, so the target is stopped naming the table and the grant, never reported as matching.
    [Test]
    public void Tier2_ADeclaredTablespaceTheDriftAccountCannotRead_StopsTheTarget_NamingTheTableAndProcess()
    {
        if (Platform != Schema.Domain.Platform.MySQL) Assert.Ignore("MariaDB has no general tablespaces.");
        var tablespace = $"rg_ts_{Guid.NewGuid():N}"[..14];
        Exec($"CREATE TABLESPACE `{tablespace}` ADD DATAFILE '{tablespace}.ibd' ENGINE=InnoDB");
        try
        {
            WriteFile("Tables", $"{Seen}.json", $$"""{ "Name": "{{Seen}}", "Tablespace": "{{tablespace}}", "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false } ] }""");
            File.Delete(System.IO.Path.Join(TemplateDir, "Tables", $"{Hidden}.json"));
            // Created in the tablespace: a deploy refuses to move an existing table between tablespaces.
            Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Seen}`");
            Deploy();
            Exec($"GRANT SELECT, EXECUTE ON `{MainDb}`.* TO '{DriftAccount}'@'%'");

            var run = RunDrift(settings: AsTheDriftAccount());

            Assert.Multiple(() =>
            {
                Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
                Assert.That(run.Report?.Drifted ?? false, Is.False, "a target whose tablespace was not read is not reported");
                Assert.That(run.Log, Has.Some.Contains($"Could not check the tablespace of {Seen}").Or.Some.Contains($"The tablespace of {Seen} could not be read"), run.Describe());
                Assert.That(run.Log, Has.Some.Contains("PROCESS"), run.Describe());
            });
        }
        finally
        {
            Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Seen}`");
            Exec($"DROP TABLESPACE `{tablespace}`");
        }
    }
}
