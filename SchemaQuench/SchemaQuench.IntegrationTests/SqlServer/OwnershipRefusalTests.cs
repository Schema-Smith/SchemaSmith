// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Linq;
using NUnit.Framework;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

// The suite's main database keeps case apart, so two spellings of a product name are two products there: this fixture
// has a database of its own, in the collation most servers have.
[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
public class OwnershipRefusalTests : OwnershipRefusalSharedTests
{
    protected override Platform Platform => Platform.SqlServer;
    private readonly string _database = $"TestMain_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..8]}";
    protected override string MainDb => _database;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override void BeforeConnecting() => OnMaster(command =>
    {
        command.CommandText = $"CREATE DATABASE [{_database}] COLLATE SQL_Latin1_General_CP1_CI_AS";
        command.CommandTimeout = 300;
        command.ExecuteNonQuery();
    });

    public override void LeaveNothingBehind()
    {
        Connection.Close();
        OnMaster(command => Schema.IntegrationTests.SqlServer.TestDatabaseDrop.Drop(command, _database));
    }

    private void OnMaster(Action<System.Data.IDbCommand> run)
    {
        using var connection = new Microsoft.Data.SqlClient.SqlConnection(TestConnection("master"));
        connection.Open();
        using var command = connection.CreateCommand();
        run(command);
    }

    protected override string Quote(string name) => $"[{name}]";
    protected override string TableSchema => "dbo";

    protected override bool OwnershipIsBesideTheTable => false;

    protected override long IndexCount(string index) => Count(
        $"SELECT COUNT(*) FROM sys.indexes WHERE [object_id] = OBJECT_ID('dbo.ownership_refusal_probe') AND [name] = '{index}'");

    // Releases up to 2026.12.0 recorded the first 50 characters of a longer product name.
    [TestCase(true)]
    [TestCase(false)]
    public void ATableRecordedUnderACutProductName_GoesOnWhenDeclaredAndStaysWhenNot(bool declared)
    {
        const string table = "ownership_refusal_probe";
        WriteTable(LongName, "", "");
        Deploy();
        Exec($"EXEC sp_updateextendedproperty N'ProductName', N'{LongName[..50]}', N'SCHEMA', N'dbo', N'TABLE', N'{table}'");

        if (declared)
        {
            Deploy();
            Assert.That(Scalar($"SELECT CONVERT(NVARCHAR(200), [value]) FROM sys.extended_properties WHERE [name] = 'ProductName' AND major_id = OBJECT_ID('dbo.{table}') AND minor_id = 0"),
                Is.EqualTo(LongName), "the record has the whole name now");
        }
        WriteTable(LongName, "", "", "ownership_refusal_renamed");
        var removed = Deploy(dropRemovedTables: true);

        Assert.That(TableCount(table), Is.EqualTo(declared ? 0 : 1), string.Join(" | ", removed.Log));
        Assert.That(removed.Log.Count(l => l != null && l.Contains("Kept table") && l.Contains(table)), Is.EqualTo(declared ? 0 : 1));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void AnIndexRecordedUnderACutProductName_GoesOnWhenDeclaredAndStaysWhenNot(bool declared)
    {
        WriteTable(LongName, "", ExtraIndex);
        Deploy();
        Exec($"EXEC sp_updateextendedproperty N'ProductName', N'{LongName[..50]}', N'SCHEMA', N'dbo', N'TABLE', N'ownership_refusal_probe', N'INDEX', N'ix_extra'");

        if (declared) Deploy();
        WriteTable(LongName, "", "");
        var removed = Deploy();

        Assert.That(IndexCount("ix_extra"), Is.EqualTo(declared ? 0 : 1), string.Join(" | ", removed.Log));
        Assert.That(removed.Log.Count(l => l != null && l.Contains("Kept index") && l.Contains("ix_extra")), Is.EqualTo(declared ? 0 : 1));
    }

    // An indexed view is recorded the same way, and another product whose name differs only in case dropped it.
    [Test]
    public void AnIndexedViewRecordedForAnotherSpellingOfTheProduct_IsDroppedOnlyOnceThisOneHasDeclaredIt()
    {
        const string view = """
            { "Schema": "[dbo]", "Name": "[iv_ownership]", "Definition": "SELECT id FROM dbo.ownership_refusal_probe",
              "Indexes": [ { "Name": "[IX_iv_ownership]", "IndexColumns": "[id]", "Clustered": true, "Unique": true } ] }
            """;
        // A template that declares no view at all runs no view step, so one stays declared throughout.
        var stays = view.Replace("iv_ownership", "iv_stays");
        DeployResult DeployAs(string product, bool withView)
        {
            WriteTable(product, "", "");
            System.IO.Directory.CreateDirectory(System.IO.Path.Join(TemplateDir, "Indexed Views"));
            WriteFile("Indexed Views", "iv_stays.json", stays);
            if (withView) WriteFile("Indexed Views", "iv_ownership.json", view);
            return Deploy();
        }
        long Views() => Count("SELECT COUNT(*) FROM sys.views WHERE name = 'iv_ownership'");
        try
        {
            DeployAs("OwnershipRefusalOwner", withView: true);
            Assert.That(Views(), Is.EqualTo(1), "setup");

            var respelled = DeployAs("ownershiprefusalowner", withView: false);
            Assert.That(Views(), Is.EqualTo(1), "the view is recorded for the other spelling: " + string.Join(" | ", respelled.Log));
            Assert.That(respelled.Log.Count(l => l != null && l.Contains("Kept indexed view") && l.Contains("[OwnershipRefusalOwner]")), Is.EqualTo(1));

            DeployAs("ownershiprefusalowner", withView: true);
            DeployAs("ownershiprefusalowner", withView: false);
            Assert.That(Views(), Is.Zero, "declared under the new spelling, then removed");
        }
        finally
        {
            Exec("DROP VIEW IF EXISTS dbo.iv_ownership; DROP VIEW IF EXISTS dbo.iv_stays");
        }
    }

    protected override void ClearOwnership(string first, string second) =>
        Exec($"IF OBJECT_ID('SchemaSmith.ProductOwnership', 'U') IS NOT NULL DELETE FROM SchemaSmith.ProductOwnership WHERE ProductName IN ('{first}', '{second}')");
}
