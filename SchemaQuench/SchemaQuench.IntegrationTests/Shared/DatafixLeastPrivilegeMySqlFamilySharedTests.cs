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
    private readonly string _password = "Df!" + Guid.NewGuid().ToString("N")[..20];

    private void DropAll()
    {
        MySqlConnector.MySqlConnection.ClearAllPools();
        Exec($"DROP USER IF EXISTS '{_account}'@'%'");
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.df_price");
        Exec($"DELETE FROM `{MainDb}`.SchemaSmith_ProductOwnership WHERE ProductName = 'DatafixLeastPrivilege'");
        Exec($"DELETE FROM `{MainDb}`.SchemaSmith_DeploymentHistory WHERE Product = 'DatafixLeastPrivilege'");
        Exec($"DELETE FROM `{MainDb}`.SchemaSmith_CompletedMigrationScripts WHERE ProductName = 'DatafixLeastPrivilege'");
    }

    [SetUp]
    public void SetUp() => DropAll();

    [TearDown]
    public void TearDown() => DropAll();

    // The documented account: reader/writer, CREATE and CREATE TEMPORARY TABLES, EXECUTE, DELETE on the run-once record,
    // and (unless left out) DELETE on the deployment record; SELECT, INSERT and UPDATE on both come with the tenant-wide grant.
    private void ArrangeTheDatafix(bool withRecordDelete)
    {
        WritePackage("""{ "FolderPath": "Before", "QuenchSlot": "Before" }""", "Before");
        WriteFile("Tables", "df_price.json", """
            { "Name": "df_price",
              "Columns": [ { "Name": "id", "DataType": "INT", "Nullable": false }, { "Name": "price", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
            """);
        Deploy();
        Exec($"INSERT INTO `{MainDb}`.df_price VALUES (1, 10)");
        Exec($"""
            CREATE USER '{_account}'@'%' IDENTIFIED BY '{_password}';
            GRANT SELECT, INSERT, UPDATE, CREATE ON `{MainDb}`.* TO '{_account}'@'%';
            GRANT CREATE TEMPORARY TABLES ON `{MainDb}`.* TO '{_account}'@'%';
            GRANT EXECUTE ON `{MainDb}`.* TO '{_account}'@'%';
            GRANT DELETE ON `{MainDb}`.`SchemaSmith_CompletedMigrationScripts` TO '{_account}'@'%';
            """);
        if (withRecordDelete)
            Exec($"GRANT DELETE ON `{MainDb}`.`SchemaSmith_DeploymentHistory` TO '{_account}'@'%'");
        WriteFile("Before", "fix-price.sql", $"UPDATE `{MainDb}`.df_price SET price = price + 1 WHERE id = 1;");
    }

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
}
