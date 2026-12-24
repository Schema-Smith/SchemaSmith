// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Collections.Generic;
using System.Data;
using Microsoft.Data.SqlClient;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace Schema.IntegrationTests.SqlServer;

/// <summary>
/// A drift check previews inside a transaction of its own. A preview that refuses must leave that transaction open: ending
/// it takes back the helpers and the changes already found, and the server adds error 266 to the refusal. Each case runs in
/// one transaction on the suite's kindled database, rolled back at the end, so nothing it creates or alters stays.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
[NonParallelizable]
public class PreviewRefusalTransactionTests
{
    private const string Product = "PrtTest";
    private const string Refusal = "refused by the test";
    private IDbConnection _connection;

    [SetUp]
    public void SetUp()
    {
        _connection = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(FixtureSetup.GetMainDbConnectionString());
        _connection.Open();
        Exec("BEGIN TRANSACTION");
        Exec("CREATE TABLE dbo.PrtParent (Id INT NOT NULL CONSTRAINT PK_PrtParent PRIMARY KEY)");
        Exec("CREATE TABLE dbo.PrtChild (Id INT NOT NULL, ParentId INT NULL)");
    }

    [TearDown]
    public void TearDown()
    {
        try { Exec("IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION"); }
        finally { _connection.Dispose(); }
    }

    private void Exec(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 300;
        cmd.ExecuteNonQuery();
    }

    private static string Child(string idType, string extra) =>
        $"[{{ \"Schema\": \"[dbo]\", \"Name\": \"[PrtChild]\", \"Columns\": [ {{ \"Name\": \"[Id]\", \"DataType\": \"{idType}\", \"Nullable\": false }},"
        + $" {{ \"Name\": \"[ParentId]\", \"DataType\": \"INT\", \"Nullable\": true }} ]{extra} }}]";

    private void PreviewTables(string json) =>
        Exec($"EXEC SchemaSmith.TableQuench @ProductName = '{Product}', @TableDefinitions = N'{json}', @WhatIf = 1, @DropTablesRemovedFromProduct = 0");

    // A pass that has no refusal of its own in a preview fails where it prints the statement that names the object.
    private void RefuseToPrint(string name) =>
        Exec($"ALTER PROCEDURE SchemaSmith.PrintWithNoWait @Message NVARCHAR(MAX) AS IF CHARINDEX('{name}', @Message) > 0 RAISERROR('{Refusal}', 16, 1)");

    private void AssertTheRefusalLeavesTheTransactionOpen(string refusal, Action preview)
    {
        var error = Assert.Throws<SqlException>(() => preview(), "setup: the preview refuses");

        var others = new List<int>();
        foreach (SqlError e in error!.Errors)
            if (e.Number < 50000) others.Add(e.Number);
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT @@TRANCOUNT";
        Assert.Multiple(() =>
        {
            Assert.That(error.Message, Does.Contain(refusal), "setup: the preview refused for the reason under test");
            Assert.That(others, Is.Empty, "the server added an error of its own to the refusal: " + error.Message);
            Assert.That(cmd.ExecuteScalar(), Is.EqualTo(1), "the refusal ended its caller's transaction");
        });
    }

    [Test]
    public void ModifiedTableQuench()
    {
        Exec("CREATE VIEW dbo.PrtView WITH SCHEMABINDING AS SELECT Id FROM dbo.PrtChild");
        AssertTheRefusalLeavesTheTransactionOpen("SCHEMABINDING", () => PreviewTables(Child("BIGINT", "")));
    }

    [Test]
    public void MissingIndexesAndConstraintsQuench()
    {
        RefuseToPrint("IX_PrtChild");
        AssertTheRefusalLeavesTheTransactionOpen(Refusal, () => PreviewTables(Child("INT",
            ", \"Indexes\": [ { \"Name\": \"[IX_PrtChild]\", \"IndexColumns\": \"[ParentId]\" } ]")));
    }

    [Test]
    public void ForeignKeyQuench()
    {
        RefuseToPrint("FK_PrtChild");
        AssertTheRefusalLeavesTheTransactionOpen(Refusal, () => PreviewTables(Child("INT",
            ", \"ForeignKeys\": [ { \"Name\": \"[FK_PrtChild]\", \"Columns\": \"[ParentId]\", \"RelatedTableSchema\": \"[dbo]\", \"RelatedTable\": \"[PrtParent]\", \"RelatedColumns\": \"[Id]\" } ]")));
    }

    [Test]
    public void SetAsideForeignKeysForDelivery()
    {
        Exec($"ALTER PROCEDURE SchemaSmith.ChangedForeignKeys @WhatIf BIT = 0, @OnlineApply VARCHAR(7) = 'OFF' AS RAISERROR('{Refusal}', 16, 1)");
        AssertTheRefusalLeavesTheTransactionOpen(Refusal, () => Exec("EXEC SchemaSmith.SetAsideForeignKeysForDelivery @WhatIf = 1"));
    }

    // The two encodings carry the procedure under one name; each is installed here for its own case.
    [TestCase("SchemaSmith.IndexOnlyQuench.sql", "[ { \"Name\": \"[PrtChild]\" } ]")]
    [TestCase("SchemaSmith.IndexOnlyXmlQuench.sql", "<Tables><Table><Name>[PrtChild]</Name></Table></Tables>")]
    public void IndexOnlyQuench(string script, string definitions)
    {
        var resolved = ForgeKindler.ResolveKindleScript(script, Platform.SqlServer, replaceParseJson: false, replaceTableDef: false);
        foreach (var batch in SqlServerBatchSplitter.Split(resolved)) Exec(batch);
        AssertTheRefusalLeavesTheTransactionOpen("Schema", () =>
            Exec($"EXEC SchemaSmith.IndexOnlyQuench @ProductName = '{Product}', @TableDefinitions = N'{definitions}', @WhatIf = 1"));
    }
}
