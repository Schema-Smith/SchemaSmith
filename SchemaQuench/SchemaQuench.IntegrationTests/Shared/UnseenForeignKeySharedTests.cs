// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A delivery whose MergeType deletes, by an account holding rights on its own database only, into a table that a table in
/// another database (on which the account has no right) references. information_schema shows that foreign key to no such
/// account, so the delivery was refused for want of a server-wide right. InnoDB's own catalog shows it to an account holding
/// PROCESS, whatever its table rights, so such an account is answered from it: a cascading child is named and refused, and
/// a child that does not cascade is no reason to refuse.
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

    private void Child(string onDelete) =>
        Exec($"CREATE TABLE `{_hidden}`.child (id INT PRIMARY KEY, pid INT NULL, FOREIGN KEY (pid) REFERENCES `{MainDb}`.uf_parent (id) ON DELETE {onDelete}) ENGINE=InnoDB");

    [Test]
    public void ACascadingChildInADatabaseTheAccountCannotSee_IsNamedAndRefused()
    {
        Child("CASCADE");
        Exec($"INSERT INTO `{_hidden}`.child VALUES (10, 2)");

        var result = Deploy(expectSuccess: false, deliverData: true, login: (Account, AccountPassword));

        Assert.Multiple(() =>
        {
            Assert.That(result.Log.Any(l => l != null && l.Contains($"`{_hidden}`.`child`") && l.Contains("ON DELETE CASCADE")), Is.True,
                "the cascade into the hidden table is named: " + string.Join(" | ", result.Log.Where(l => l != null && l.StartsWith("ERROR", StringComparison.Ordinal))));
            Assert.That(Count($"SELECT COUNT(*) FROM `{_hidden}`.child"), Is.EqualTo(1), "the hidden child's row was deleted");
        });
    }

    // Without PROCESS (or a server-wide table right) the account cannot see the hidden table's foreign key at all. An
    // account of its own, never given PROCESS: a session of one that had it keeps it after a REVOKE.
    [Test]
    public void WithoutProcess_TheDeliveryIsRefused_NamingTheGrants()
    {
        const string noProcess = "ss_dly_noprocess";
        Exec($"DROP USER IF EXISTS '{noProcess}'@'%'");
        Exec($"CREATE USER '{noProcess}'@'%' IDENTIFIED BY '{AccountPassword}'");
        Exec($"GRANT ALL ON `{MainDb}`.* TO '{noProcess}'@'%'");
        Child("CASCADE");
        Exec($"INSERT INTO `{_hidden}`.child VALUES (10, 2)");

        DeployResult result;
        try
        {
            result = Deploy(expectSuccess: false, deliverData: true, login: (noProcess, AccountPassword));
        }
        finally
        {
            Exec($"DROP USER IF EXISTS '{noProcess}'@'%'");
        }

        Assert.Multiple(() =>
        {
            Assert.That(result.Log.Any(l => l != null && l.Contains("cannot see every table that could hold a foreign key into it")
                                            && l.Contains("GRANT REFERENCES ON *.*") && l.Contains("or GRANT PROCESS ON *.*")), Is.True,
                "the refusal names both grants: " + string.Join(" | ", result.Log.Where(l => l != null && l.StartsWith("ERROR", StringComparison.Ordinal))));
            Assert.That(Count($"SELECT COUNT(*) FROM `{_hidden}`.child"), Is.EqualTo(1), "the hidden child's row was deleted");
        });
    }

    [Test]
    public void AChildThatDoesNotCascade_IsNoReasonToRefuse()
    {
        Child("RESTRICT");

        var result = Deploy(expectSuccess: false, deliverData: true, login: (Account, AccountPassword));

        Assert.Multiple(() =>
        {
            Assert.That(result.Failure?.Error, Is.Null, "the delivery was refused");
            Assert.That(result.Log.Where(l => l != null && (l.Contains("cannot see every table") || l.Contains("ON DELETE CASCADE"))), Is.Empty);
            Assert.That(Count($"SELECT COUNT(*) FROM `{MainDb}`.uf_parent"), Is.EqualTo(1), "the delete merge did not run");
        });
    }
}
