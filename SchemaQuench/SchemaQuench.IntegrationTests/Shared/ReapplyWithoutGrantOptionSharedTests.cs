// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// MySQL and MariaDB: putting back the grants a dropped module lost runs with the deploy account's own rights. An account
/// that may not give the grant is told so: the run stops, the module is in place with its new body, and the grant it
/// could not put back is listed for a person to apply, not applied in part.
/// </summary>
[NonParallelizable]
public abstract class ReapplyWithoutGrantOptionSharedTests : ObjectScriptDeployFixture
{
    protected sealed override string ProductName => "ReapplyNoGrantOptionProduct";
    private const string Account = "ss_no_grant_option", AccountPassword = "No-Grant-Option-2026x";

    [SetUp]
    public void AModuleWithAGrant_AndADeployAccountWithoutGrantOption()
    {
        MySqlConnector.MySqlConnection.ClearAllPools();
        foreach (var drop in MySqlFamilyDroppedModule.DropStatements) Exec(drop);
        Exec($"DROP USER IF EXISTS '{Account}'@'%'");
        Exec(MySqlFamilyDroppedModule.CreateGrantee);
        Exec($"CREATE USER '{Account}'@'%' IDENTIFIED BY '{AccountPassword}'");
        Exec($"GRANT ALL ON `{MainDb}`.* TO '{Account}'@'%'");
        WritePackage("""{ "FolderPath": "Procedures", "QuenchSlot": "Objects", "ObjectType": "Procedures" }""", "Procedures");
        WriteFile("Procedures", "p_perm.sql", MySqlFamilyDroppedModule.ProcedureScript("SELECT 1"));
        Deploy();
        // The deploy account creates the module itself: MySQL 8 lets an account without SYSTEM_USER drop only routines
        // whose definer lacks it, and the admin's would be refused for that reason rather than the one under test.
        Exec("DROP PROCEDURE IF EXISTS `p_perm`");
        Deploy(skipUnchanged: false, login: (Account, AccountPassword));
        Exec(MySqlFamilyDroppedModule.GrantExecute(MainDb));
    }

    [TearDown]
    public void DropThem()
    {
        foreach (var drop in MySqlFamilyDroppedModule.DropStatements) Exec(drop);
        Exec($"DROP USER IF EXISTS '{Account}'@'%'");
    }

    [Test]
    public void ADeployAccountThatMayNotGiveTheGrant_StopsWithTheGrantListed()
    {
        Assert.That(Count(MySqlFamilyDroppedModule.ExecuteGrantCount(MainDb)), Is.EqualTo(1), "setup: the grant is in place");
        WriteFile("Procedures", "p_perm.sql", MySqlFamilyDroppedModule.ProcedureScript("SELECT 2"));

        var result = Deploy(expectSuccess: false, login: (Account, AccountPassword));

        var said = string.Join(" | ", result.Log.Where(l => l != null && (l.Contains("could not be put back", StringComparison.Ordinal) || l.StartsWith("ERROR", StringComparison.Ordinal))));
        Assert.Multiple(() =>
        {
            Assert.That(said, Does.Contain("the grants its DROP took off p_perm could not be put back"), "the run did not say the grant could not be put back");
            Assert.That(said, Does.Contain("GRANT EXECUTE ON PROCEDURE").And.Contain("perm_user"), "the grant to put back by hand is not listed");
            Assert.That(Scalar($"SELECT ROUTINE_DEFINITION FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = '{MainDb}' AND ROUTINE_NAME = 'p_perm'")?.ToString(),
                Does.Contain("SELECT 2"), "the module is not in place with its new body");
            Assert.That(Count(MySqlFamilyDroppedModule.ExecuteGrantCount(MainDb)), Is.Zero, "the grant was put back by an account that may not give it");
        });
    }
}
