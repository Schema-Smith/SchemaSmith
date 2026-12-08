// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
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

    private readonly string _account = "df_lp_" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _owner = "df_own_" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _grantee = "df_use_" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _password = "Df!" + Guid.NewGuid().ToString("N")[..20];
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
    public void SetUp() => DropAll();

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

    // Putting the grants back runs as the caller, which may not write the progress table or the change audit: neither is a
    // reason to leave the grants off. With GRANT OPTION on the database the script runs and the grant comes back.
    [Test]
    public void ADatafixObjectScript_AsTheDocumentedAccount_PutsTheGrantsBack()
    {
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
}
