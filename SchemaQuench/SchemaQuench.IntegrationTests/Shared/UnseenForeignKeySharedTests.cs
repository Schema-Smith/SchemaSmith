// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Delivery;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A delivery whose MergeType deletes, by an account holding rights on its own database only, into a table that a table in
/// another database (on which the account has no right) references. information_schema shows that foreign key to no such
/// account, so the delivery was refused for want of a server-wide right. InnoDB's own catalog shows it to an account that can
/// read it, whatever its table rights, so such an account is answered from it: a cascading child is named and refused, and
/// a child that does not cascade is no reason to refuse. Who can read the catalog is the server's to say (PROCESS on current
/// servers, any account on MySQL 8.0.11 to at least 8.0.28, measured), so each test asks it as the account. Where the catalog
/// does not record a key's rule (MySQL before 8.0.16) a key whose child the account cannot read is refused by name, whatever
/// its rule. On every path the hidden child's row must survive.
/// </summary>
[NonParallelizable]
public abstract class UnseenForeignKeySharedTests : ObjectScriptDeployFixture
{
    private const string Account = "ss_dly_dbonly", AccountPassword = "Dly-DbOnly-2026x";
    private string _hidden = "";

    [SetUp]
    public void AHiddenDatabaseAndAnAccount()
    {
        // A global right (PROCESS) is read when a session starts: a pooled session from another test would carry the old one.
        MySqlConnector.MySqlConnection.ClearAllPools();
        _hidden = $"hid_{Guid.NewGuid():N}"[..20];
        // Below 8.0 MySQL has no JSON_TABLE, so the deploy downgrades the delivery: nothing is deleted, and there is no
        // cascade for the guard to refuse.
        if (Platform == Platform.MySQL && Scalar("SELECT VERSION()")?.ToString() is { } version && version.StartsWith("5.", StringComparison.Ordinal))
            Assert.Ignore("Data delivery requires MySQL 8.0 (JSON_TABLE); this target downgrades it, so no delivery deletes a row a hidden table's key cascades from.");
        Exec($"DROP USER IF EXISTS '{Account}'@'%'");
        Exec($"CREATE DATABASE `{_hidden}`");
        Exec($"CREATE USER '{Account}'@'%' IDENTIFIED BY '{AccountPassword}'");
        Exec($"GRANT ALL ON `{MainDb}`.* TO '{Account}'@'%'");
        Exec($"GRANT PROCESS ON *.* TO '{Account}'@'%'");
        WritePackage("");
        WriteFile("Tables", "uf_parent.json", """
            { "Name": "uf_parent", "Columns": [ { "Name": "id", "DataType": "int", "Nullable": false } ],
              "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ],
              "DataDelivery": { "ContentFile": "uf_parent.tabledata", "MergeType": "Insert/Update/Delete" } }
            """);
        WriteFile("", "uf_parent.tabledata", "[ { \"id\": 1 } ]");
        Deploy(deliverData: true);
        Exec($"INSERT INTO `{MainDb}`.uf_parent VALUES (2)");
    }

    [TearDown]
    public void DropThem()
    {
        Exec($"DROP DATABASE IF EXISTS `{_hidden}`");
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.uf_parent");
        Exec($"DROP USER IF EXISTS '{Account}'@'%'");
    }

    // Whether this account can read InnoDB's foreign-key catalog, asked of the server as the account itself.
    private bool CatalogReadsFor(string user)
    {
        var builder = new MySqlConnector.MySqlConnectionStringBuilder(TestConnection(MainDb)) { UserID = user, Password = AccountPassword, Pooling = false };
        using var connection = new MySqlConnector.MySqlConnection(builder.ConnectionString);
        connection.Open();
        foreach (var view in new[] { "INNODB_FOREIGN", "INNODB_SYS_FOREIGN" })
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"SELECT ID FROM information_schema.{view} LIMIT 1";
            try { using var reader = cmd.ExecuteReader(); while (reader.Read()) { } return true; }
            catch (MySqlConnector.MySqlException) { /* the other version's view, or no right to read it */ }
        }
        return false;
    }

    private bool RuleIsRecorded() => DataDeliveryProcessor.InnoDbForeignKeyRuleIsRecorded(Scalar("SELECT VERSION()")?.ToString());

    private string Errors(DeployResult result) => string.Join(" | ", result.Log.Where(l => l != null && l.StartsWith("ERROR", StringComparison.Ordinal)));

    // The refusal a key into uf_parent from the hidden child draws from an account that reads the catalog: named as a cascade
    // where the server records the rule, named as a key whose rule it cannot read where it does not.
    private void AssertTheHiddenKeyIsRefusedByName(DeployResult result, bool cascades)
    {
        var named = RuleIsRecorded()
            ? result.Log.Any(l => l != null && l.Contains($"`{_hidden}`.`child`") && l.Contains("ON DELETE CASCADE"))
            : result.Log.Any(l => l != null && l.Contains($"`{_hidden}`.`child`") && l.Contains("whose delete rule this account cannot read") && l.Contains("REFERENCES"));
        Assert.Multiple(() =>
        {
            Assert.That(named, Is.True, (cascades ? "the cascade" : "the key whose rule cannot be read") + " into the hidden table is named: " + Errors(result));
            Assert.That(Count($"SELECT COUNT(*) FROM `{_hidden}`.child"), Is.EqualTo(1), "the hidden child's row was deleted");
            Assert.That(Count($"SELECT COUNT(*) FROM `{MainDb}`.uf_parent"), Is.EqualTo(2), "the delete merge ran");
        });
    }

    private void Child(string onDelete) =>
        Exec($"CREATE TABLE `{_hidden}`.child (id INT PRIMARY KEY, pid INT NULL, FOREIGN KEY (pid) REFERENCES `{MainDb}`.uf_parent (id) ON DELETE {onDelete}) ENGINE=InnoDB");

    [Test]
    public void ACascadingChildInADatabaseTheAccountCannotSee_IsNamedAndRefused()
    {
        Child("CASCADE");
        Exec($"INSERT INTO `{_hidden}`.child VALUES (10, 2)");

        var result = Deploy(expectSuccess: false, deliverData: true, login: (Account, AccountPassword));

        AssertTheHiddenKeyIsRefusedByName(result, cascades: true);
    }

    // An account of its own, never given PROCESS: a session of one that had it keeps it after a REVOKE.
    private DeployResult DeployAsAnAccountWithoutProcess(out bool catalogReads)
    {
        const string noProcess = "ss_dly_noprocess";
        Exec($"DROP USER IF EXISTS '{noProcess}'@'%'");
        Exec($"CREATE USER '{noProcess}'@'%' IDENTIFIED BY '{AccountPassword}'");
        Exec($"GRANT ALL ON `{MainDb}`.* TO '{noProcess}'@'%'");
        Child("CASCADE");
        Exec($"INSERT INTO `{_hidden}`.child VALUES (10, 2)");
        try
        {
            catalogReads = CatalogReadsFor(noProcess);
            return Deploy(expectSuccess: false, deliverData: true, login: (noProcess, AccountPassword));
        }
        finally
        {
            Exec($"DROP USER IF EXISTS '{noProcess}'@'%'");
        }
    }

    // Where the server shows InnoDB's catalog only to an account holding PROCESS, one without it (or a server-wide table
    // right) cannot see the hidden table's foreign key at all, and is refused, naming the grants.
    [Test]
    public void WithoutProcess_WhereTheCatalogNeedsIt_TheDeliveryIsRefused_NamingTheGrants()
    {
        var result = DeployAsAnAccountWithoutProcess(out var catalogReads);
        if (catalogReads) Assert.Ignore("this server shows InnoDB's catalog to an account without PROCESS; the next test is for it");

        Assert.Multiple(() =>
        {
            Assert.That(result.Log.Any(l => l != null && l.Contains("cannot see every table that could hold a foreign key into it")
                                            && l.Contains("GRANT REFERENCES ON *.*") && l.Contains("or GRANT PROCESS ON *.*")), Is.True,
                "the refusal names both grants: " + Errors(result));
            Assert.That(Count($"SELECT COUNT(*) FROM `{_hidden}`.child"), Is.EqualTo(1), "the hidden child's row was deleted");
        });
    }

    // MySQL 8.0.11 to at least 8.0.28 show the catalog to an account without PROCESS (measured), so its view is complete and
    // the cascade into the hidden table is refused by name, as for an account holding PROCESS. On 8.0.13-8.0.15 this run
    // deleted the hidden child's row before the catalog's rule was read from information_schema there.
    [Test]
    public void WithoutProcess_WhereTheCatalogReadsAnyway_TheCascadeIsRefusedByName()
    {
        var result = DeployAsAnAccountWithoutProcess(out var catalogReads);
        if (!catalogReads) Assert.Ignore("this server shows InnoDB's catalog only to an account holding PROCESS; the previous test is for it");

        AssertTheHiddenKeyIsRefusedByName(result, cascades: true);
    }

    [Test]
    public void AChildThatDoesNotCascade_IsNoReasonToRefuse()
    {
        if (!RuleIsRecorded()) Assert.Ignore("this server does not record a key's rule in InnoDB's catalog; the next test is for it");
        Child("RESTRICT");

        var result = Deploy(expectSuccess: false, deliverData: true, login: (Account, AccountPassword));

        Assert.Multiple(() =>
        {
            Assert.That(result.Failure?.Error, Is.Null, "the delivery was refused");
            Assert.That(result.Log.Where(l => l != null && (l.Contains("cannot see every table") || l.Contains("ON DELETE CASCADE"))), Is.Empty);
            Assert.That(Count($"SELECT COUNT(*) FROM `{MainDb}`.uf_parent"), Is.EqualTo(1), "the delete merge did not run");
        });
    }

    // Where the catalog does not record a key's rule (MySQL before 8.0.16), a key from a table the account cannot read could
    // cascade for all it can tell, so it is refused by name even when it does not: the safe answer, and the refusal says
    // what lets the account read the rule.
    [TestCase("RESTRICT")]
    [TestCase("NO ACTION")]
    public void AChildThatDoesNotCascade_WhereTheCatalogDoesNotRecordTheRule_IsRefusedByName(string onDelete)
    {
        if (RuleIsRecorded()) Assert.Ignore("this server records a key's rule in InnoDB's catalog; the previous test is for it");
        Child(onDelete);
        // A row of its own that the delete would have to get past, so the refusal is shown to have left it.
        Exec($"INSERT INTO `{_hidden}`.child VALUES (10, 2)");

        var result = Deploy(expectSuccess: false, deliverData: true, login: (Account, AccountPassword));

        AssertTheHiddenKeyIsRefusedByName(result, cascades: false);
    }
}
