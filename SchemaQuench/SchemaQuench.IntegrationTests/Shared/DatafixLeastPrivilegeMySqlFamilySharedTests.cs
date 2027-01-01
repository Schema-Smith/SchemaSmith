// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A data fix (KindleTheForge and UpdateTables off) on MySQL and MariaDB as the documented least-privilege account
/// (datafix-role-grants.md), run through the product so the deployment record is written: with the documented grants the
/// record is kept; without DELETE on the record the finished row is kept and the retention prune says it could not remove
/// older rows. Warnings fail these runs (--ExitNonZeroOnWarning), so a warning would show as exit 1.
/// </summary>
public abstract class DatafixLeastPrivilegeMySqlFamilySharedTests : ObjectScriptDeployFixture
{
    protected override string ProductName => "DatafixLeastPrivilege";

    // New accounts for each test, so one test's rights cannot reach the next through an account of the same name. Measured on
    // MySQL 5.7.22: with one set of names per fixture, the ALTER ROUTINE and EXECUTE on the database one test gave its account
    // were still in force for the next test's account of the same name after DROP USER and CREATE USER, and changed its outcome.
    private string _account, _owner, _grantee, _password;
    private const string Routine = "df_lp_routine";

    private void DropAll()
    {
        MySqlConnector.MySqlConnection.ClearAllPools();
        Exec($"DROP USER IF EXISTS '{_account}'@'%'");
        Exec($"DROP USER IF EXISTS '{_owner}'@'%'");
        Exec($"DROP USER IF EXISTS '{_grantee}'@'%'");
        Exec($"DROP PROCEDURE IF EXISTS `{MainDb}`.{Routine}");
        Exec($"DELETE FROM `{MainDb}`.SchemaSmith_ScriptStamp WHERE ProductName = 'DatafixLeastPrivilege'");
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.df_price");
        Exec($"DELETE FROM `{MainDb}`.SchemaSmith_ProductOwnership WHERE ProductName = 'DatafixLeastPrivilege'");
        Exec($"DELETE FROM `{MainDb}`.SchemaSmith_DeploymentHistory WHERE Product = 'DatafixLeastPrivilege'");
        Exec($"DELETE FROM `{MainDb}`.SchemaSmith_CompletedMigrationScripts WHERE ProductName = 'DatafixLeastPrivilege'");
    }

    [SetUp]
    public void SetUp()
    {
        _account = "df_lp_" + Guid.NewGuid().ToString("N")[..8];
        _owner = "df_own_" + Guid.NewGuid().ToString("N")[..8];
        _grantee = "df_use_" + Guid.NewGuid().ToString("N")[..8];
        _password = "Df!" + Guid.NewGuid().ToString("N")[..20];
        DropAll();
    }

    [TearDown]
    public void TearDown() => DropAll();

    // The documented account, table by table as datafix-role-grants.md gives it, nothing database-wide: the table the fix
    // changes, the run-once record, the deployment record (DELETE unless left out) and the progress messages.
    private void ArrangeTheDatafix(bool withRecordDelete, bool withObjectScript = false)
    {
        WritePackage("""{ "FolderPath": "Before", "QuenchSlot": "Before" }, { "FolderPath": "Procedures", "QuenchSlot": "Objects", "ObjectType": "Procedures" }""",
            "Before", "Procedures");
        WriteFile("Tables", "df_price.json", """
            { "Name": "df_price",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "price", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
            """);
        Deploy();
        Exec($"INSERT INTO `{MainDb}`.df_price VALUES (1, 10)");
        Exec($"""
            CREATE USER '{_account}'@'%' IDENTIFIED BY '{_password}';
            GRANT SELECT, UPDATE ON `{MainDb}`.`df_price` TO '{_account}'@'%';
            GRANT SELECT, INSERT, DELETE ON `{MainDb}`.`SchemaSmith_CompletedMigrationScripts` TO '{_account}'@'%';
            GRANT SELECT, INSERT, UPDATE{(withRecordDelete ? ", DELETE" : "")} ON `{MainDb}`.`SchemaSmith_DeploymentHistory` TO '{_account}'@'%';
            GRANT SELECT ON `{MainDb}`.`SchemaSmith_StatusMessages` TO '{_account}'@'%';
            """);
        WriteFile("Before", "fix-price.sql", $"UPDATE `{MainDb}`.df_price SET price = price + 1 WHERE id = 1;");
        if (!withObjectScript) return;

        // A routine an ordinary deploy account left (MySQL lets only a SYSTEM_USER holder drop one a SYSTEM_USER holder
        // defined), that someone holds EXECUTE on; and the page's object-script lines, still nothing on the progress table
        // or the change audit beyond reading progress.
        Exec($"""
            CREATE USER '{_owner}'@'%' IDENTIFIED BY '{_password}';
            GRANT ALL ON `{MainDb}`.* TO '{_owner}'@'%';
            CREATE DEFINER = '{_owner}'@'%' PROCEDURE `{MainDb}`.{Routine}() SELECT 1;
            CREATE USER '{_grantee}'@'%' IDENTIFIED BY '{_password}';
            GRANT EXECUTE ON PROCEDURE `{MainDb}`.{Routine} TO '{_grantee}'@'%';
            GRANT SELECT, INSERT, DELETE ON `{MainDb}`.`SchemaSmith_ScriptStamp` TO '{_account}'@'%';
            GRANT EXECUTE ON PROCEDURE `{MainDb}`.SchemaSmith_CapturePermissions TO '{_account}'@'%';
            GRANT EXECUTE ON PROCEDURE `{MainDb}`.SchemaSmith_ReapplyPermissions TO '{_account}'@'%';
            GRANT CREATE ROUTINE ON `{MainDb}`.* TO '{_account}'@'%';
            GRANT ALTER ROUTINE ON PROCEDURE `{MainDb}`.{Routine} TO '{_account}'@'%';
            GRANT GRANT OPTION ON `{MainDb}`.* TO '{_account}'@'%';
            """);
        WriteFile("Procedures", $"{Routine}.sql", $"DROP PROCEDURE IF EXISTS `{Routine}`;\nDELIMITER //\nCREATE PROCEDURE `{Routine}`() SELECT 2 //\nDELIMITER ;\n");
    }

    // The grantee's EXECUTE on the routine, which the script's DROP takes away.
    private long GranteeGrants() =>
        Count($"SELECT COUNT(*) FROM mysql.procs_priv WHERE CONVERT(Db USING utf8mb4) COLLATE utf8mb4_general_ci = '{MainDb}' AND User = '{_grantee}' AND Routine_name = '{Routine}'");

    private DriftRun RunTheDatafix() => RunDrift("--ExitNonZeroOnWarning", new Dictionary<string, string>
    {
        ["KindleTheForge"] = "false", ["UpdateTables"] = "false", ["TrackRunOnceMigrations"] = "true",
        ["Target:User"] = _account, ["Target:Password"] = _password
    });

    private long FinishedRows() =>
        Count($"SELECT COUNT(*) FROM `{MainDb}`.SchemaSmith_DeploymentHistory WHERE Product = 'DatafixLeastPrivilege' AND Outcome = 'Success'");

    [Test]
    public void ADatafixRun_AsTheDocumentedAccount_KeepsADeploymentRecord()
    {
        ArrangeTheDatafix(withRecordDelete: true);

        var run = RunTheDatafix();
        var again = RunTheDatafix();

        Assert.Multiple(() =>
        {
            foreach (var (label, r) in new[] { ("first", run), ("again", again) })
            {
                Assert.That(r.ExitCode, Is.EqualTo(0), $"{label}: {r.Describe()}");
                Assert.That(r.Log, Has.None.Contains("deployment record could not be").And.None.Contains("could not be removed"), $"{label}: {r.Describe()}");
                Assert.That(r.Log.Where(l => l != null && (l.StartsWith("WARN") || l.StartsWith("ERROR"))), Is.Empty, $"{label}: {r.Describe()}");
            }
            Assert.That(FinishedRows(), Is.EqualTo(2), "both runs were recorded");
            Assert.That(Count($"SELECT price FROM `{MainDb}`.df_price WHERE id = 1"), Is.EqualTo(11), "the fix applied once");
        });
    }

    [Test]
    public void ADatafixRun_ThatCannotPrune_KeepsItsFinishedRow_AndSaysSo()
    {
        ArrangeTheDatafix(withRecordDelete: false);

        var run = RunTheDatafix();

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(0), "--ExitNonZeroOnWarning: " + run.Describe());
            Assert.That(run.Log, Has.Some.Contains("older than the retention could not be removed").And.None.Contains("stays Started"), run.Describe());
            Assert.That(run.Log.Where(l => l != null && (l.StartsWith("WARN") || l.StartsWith("ERROR"))), Is.Empty, run.Describe());
            Assert.That(FinishedRows(), Is.EqualTo(1), "the row was finished");
        });
    }

    // MySQL 5.7.16 to 5.7.22 and MariaDB 10.2.13 to 10.2.16 give the account that creates a routine no right on it (warning
    // 1404; MySQL fixed it in 5.7.23, MariaDB in 10.2.17), so an account with GRANT OPTION on the database has nothing on the
    // re-created routine to pass on. Decided by the server's version, not by which band runs the test.
    private bool CreatorGetsNoRightsOnItsRoutine()
    {
        var version = Regex.Match(Convert.ToString(Scalar("SELECT VERSION()"), CultureInfo.InvariantCulture) ?? "", @"^(\d+)\.(\d+)\.(\d+)");
        if (!version.Success) return false;
        int Part(int i) => int.Parse(version.Groups[i].Value, CultureInfo.InvariantCulture);
        return (Part(1), Part(2)) switch { (5, 7) => Part(3) < 23, (10, 2) => Part(3) < 17, _ => false };
    }

    private List<string> Rows(string sql)
    {
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) rows.Add(Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture));
        return rows;
    }

    // Every right held on the routine, by whom: the rows a drop removes and a put-back restores.
    private List<string> RoutineRights() =>
        Rows($"SELECT CONCAT(User, ' ', Proc_priv) FROM mysql.procs_priv WHERE CONVERT(Db USING utf8mb4) COLLATE utf8mb4_general_ci = '{MainDb}' AND Routine_name = '{Routine}' ORDER BY 1");

    private List<string> GrantsOf(string user) => Rows($"SHOW GRANTS FOR '{user}'@'%'");

    // Putting the grants back runs as the caller, which may not write the progress table or the change audit: neither is a
    // reason to leave the grants off. With GRANT OPTION on the database the script runs and the grant comes back.
    [Test]
    public void ADatafixObjectScript_AsTheDocumentedAccount_PutsTheGrantsBack()
    {
        if (CreatorGetsNoRightsOnItsRoutine()) Assert.Ignore("this server gives a routine's creator no right on it; the next test is for it");
        ArrangeTheDatafix(withRecordDelete: true, withObjectScript: true);

        var run = RunTheDatafix();

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(0), "--ExitNonZeroOnWarning: " + run.Describe());
            Assert.That(run.Log.Where(l => l != null && (l.StartsWith("WARN") || l.StartsWith("ERROR"))), Is.Empty, run.Describe());
            Assert.That(Scalar($"SELECT ROUTINE_DEFINITION FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = '{MainDb}' AND ROUTINE_NAME = '{Routine}'")?.ToString(),
                Does.Contain("2"), "the script ran");
            Assert.That(GranteeGrants(), Is.EqualTo(1), "and the grant its DROP took away was put back");
        });
    }

    // On those servers the documented account's run applies the script and fails, listing the grants to put back; nothing is
    // left with more rights than before, and the listed grants, run by an account that holds the rights, restore exactly
    // what the drop took.
    [Test]
    public void ADatafixObjectScript_OnAServerThatGivesTheCreatorNoRightsOnIt_FailsListingTheGrants_WhichPutThemBack()
    {
        if (!CreatorGetsNoRightsOnItsRoutine()) Assert.Ignore("this server gives a routine's creator its rights on it");
        ArrangeTheDatafix(withRecordDelete: true, withObjectScript: true);
        var rightsBefore = RoutineRights();
        var accountBefore = GrantsOf(_account);
        var granteeBefore = GrantsOf(_grantee);

        var run = RunTheDatafix();

        var log = string.Join("\n", run.Log.Where(l => l != null));
        var listed = Regex.Matches(log, @"^GRANT [^\r\n]+;", RegexOptions.Multiline).Select(m => m.Value).Distinct().ToList();
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(2), run.Describe());
            Assert.That(log, Does.Contain($"The script applied, but the grants its DROP took off {Routine} could not be put back").And.Contain("Put them back by hand:"),
                run.Describe());
            Assert.That(log, Does.Contain("gives the account that creates a routine no right on it").And.Contain("ALTER ROUTINE and EXECUTE on the database"), "the cause, and the two ways out");
            Assert.That(listed, Is.EquivalentTo(new[]
            {
                $"GRANT ALTER ROUTINE ON PROCEDURE `{MainDb}`.`{Routine}` TO '{_account}'@'%';",
                $"GRANT EXECUTE ON PROCEDURE `{MainDb}`.`{Routine}` TO '{_grantee}'@'%';"
            }), "the grants listed to put back by hand");
            Assert.That(Scalar($"SELECT ROUTINE_DEFINITION FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = '{MainDb}' AND ROUTINE_NAME = '{Routine}'")?.ToString(),
                Does.Contain("2"), "the script applied");
            Assert.That(RoutineRights(), Is.Empty, "no right on the routine is left");
            Assert.That(GrantsOf(_account), Is.SubsetOf(accountBefore), "the deploy account holds no right it did not hold before");
            Assert.That(GrantsOf(_grantee), Is.SubsetOf(granteeBefore), "the other account holds no right it did not hold before");
        });

        foreach (var grant in listed)
            Exec(grant);
        Assert.That(RoutineRights(), Is.EqualTo(rightsBefore), "the listed grants, run by an account that holds the rights, put back what the drop took");
    }

    // The way round it the page gives for those servers: ALTER ROUTINE and EXECUTE on the database (every routine there), with
    // which the script runs and the grants come back. It holds on every server.
    [Test]
    public void ADatafixObjectScript_ByAnAccountWithRoutineRightsOnTheDatabase_PutsTheGrantsBack()
    {
        ArrangeTheDatafix(withRecordDelete: true, withObjectScript: true);
        Exec($"GRANT ALTER ROUTINE, EXECUTE ON `{MainDb}`.* TO '{_account}'@'%'");

        var run = RunTheDatafix();

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.EqualTo(0), "--ExitNonZeroOnWarning: " + run.Describe());
            Assert.That(run.Log.Where(l => l != null && (l.StartsWith("WARN") || l.StartsWith("ERROR"))), Is.Empty, run.Describe());
            Assert.That(Scalar($"SELECT ROUTINE_DEFINITION FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = '{MainDb}' AND ROUTINE_NAME = '{Routine}'")?.ToString(),
                Does.Contain("2"), "the script ran");
            Assert.That(GranteeGrants(), Is.EqualTo(1), "and the grant its DROP took away was put back");
        });
    }
}
