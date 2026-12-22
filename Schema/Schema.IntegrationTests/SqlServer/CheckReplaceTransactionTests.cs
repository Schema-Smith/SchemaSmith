// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using Microsoft.Data.SqlClient;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;

namespace Schema.IntegrationTests.SqlServer;

/// <summary>
/// A changed check is replaced in one transaction by the keys step. When the stored rows refuse the new definition, the
/// old check stays and the refusal leaves no transaction open on the caller's connection, where it would hold the
/// table's locks and take the caller's next statements into a transaction it never began. Uses the suite's kindled
/// database and isolates by name.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[TestFixture]
[NonParallelizable]
public class CheckReplaceTransactionTests
{
    private const string Product = "CrtTest";
    private const string Table = "CrtOrders";
    private IDbConnection _connection;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _connection = DbConnectionFactory.ForPlatform(Platform.SqlServer).GetDbConnection(FixtureSetup.GetMainDbConnectionString());
        _connection.Open();
        DropOwnObjects();
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        if (_connection == null) return;
        try { DropOwnObjects(); }
        finally { _connection.Close(); _connection.Dispose(); }
    }

    [SetUp]
    public void SetUp() => DropOwnObjects();

    private void DropOwnObjects() => Exec($@"IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
                                            IF OBJECT_ID('dbo.{Table}', 'U') IS NOT NULL DROP TABLE dbo.{Table};
                                            DELETE FROM SchemaSmith.ProductOwnership WHERE ProductName = '{Product}';");

    private void Exec(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 300;
        cmd.ExecuteNonQuery();
    }

    private string Str(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        var r = cmd.ExecuteScalar();
        return r == null || r == DBNull.Value ? null : r.ToString();
    }

    private void Deploy(string json)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandTimeout = 300;
        cmd.CommandText = $"EXEC SchemaSmith.TableQuench @ProductName = '{Product}', @TableDefinitions = N'{json.Replace("'", "''")}', @DropTablesRemovedFromProduct = 0";
        cmd.ExecuteNonQuery();
    }

    private static string Package(string namedCheck, string columnCheck) =>
        $"[{{ \"Schema\": \"[dbo]\", \"Name\": \"[{Table}]\", \"Columns\": ["
        + " { \"Name\": \"[Id]\", \"DataType\": \"INT\", \"Nullable\": false },"
        + $" {{ \"Name\": \"[Qty]\", \"DataType\": \"INT\", \"Nullable\": true, \"CheckExpression\": \"{columnCheck}\" }},"
        + " { \"Name\": \"[Price]\", \"DataType\": \"INT\", \"Nullable\": true } ],"
        + $" \"Indexes\": [ {{ \"Name\": \"[PK_{Table}]\", \"IndexColumns\": \"[Id]\", \"PrimaryKey\": true, \"Unique\": true, \"Clustered\": true }} ],"
        + $" \"CheckConstraints\": [ {{ \"Name\": \"[CK_{Table}_Price]\", \"Expression\": \"{namedCheck}\" }} ] }}]";

    private string Definitions() => Str(
        $"SELECT STRING_AGG(ISNULL(COL_NAME(parent_object_id, NULLIF(parent_column_id, 0)), '-') + ':' + [definition], ',') WITHIN GROUP (ORDER BY parent_column_id) " +
        $"FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID('dbo.{Table}')");

    [TestCase("[Price] > 10", "[Qty] >= 0", TestName = "ANamedCheck_TheRowsRefuse_StaysAsItWas_AndNoTransactionIsLeftOpen")]
    [TestCase("[Price] > 0", "[Qty] >= 10", TestName = "AColumnCheck_TheRowsRefuse_StaysAsItWas_AndNoTransactionIsLeftOpen")]
    public void AChangedCheckTheRowsRefuse(string namedCheck, string columnCheck)
    {
        Deploy(Package("[Price] > 0", "[Qty] >= 0"));
        Exec($"INSERT dbo.{Table} (Id, Qty, Price) VALUES (1, 5, 5)");
        var before = Definitions();
        Assert.That(before, Is.EqualTo("Qty:([Qty]>=(0)),Price:([Price]>(0))"), "the first deploy creates both checks");

        var refusal = Assert.Throws<SqlException>(() => Deploy(Package(namedCheck, columnCheck)), "the stored row refuses the new definition");

        // @@TRANCOUNT read after the batch is 0 either way: the engine rolls back a doomed transaction at the batch's end.
        // A CATCH that leaves it doomed adds 266 (transaction count mismatch) and 3998 (rolled back at batch end).
        var numbers = new System.Collections.Generic.List<int>();
        foreach (SqlError e in refusal!.Errors) numbers.Add(e.Number);
        Assert.Multiple(() =>
        {
            Assert.That(refusal.Message, Does.Contain("Msg 547"), "the engine's refusal reaches the caller");
            Assert.That(numbers, Has.None.EqualTo(266).And.None.EqualTo(3998), "the refusal rolled its transaction back in the CATCH: " + refusal.Message);
            Assert.That(refusal.Message, Does.Not.Contain("Msg 266").And.Not.Contain("Msg 3998"), "no transaction-count noise in the refusal");
            Assert.That(Str("SELECT @@TRANCOUNT"), Is.EqualTo("0"), "the refused replace rolled back its transaction instead of leaving it open");
            Assert.That(Definitions(), Is.EqualTo(before), "both checks stay as they were");
        });
    }
}
