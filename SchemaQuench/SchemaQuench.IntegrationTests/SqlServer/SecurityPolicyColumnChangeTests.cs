// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using SchemaQuench.IntegrationTests.Shared;

namespace SchemaQuench.IntegrationTests.SqlServer;

/// <summary>
/// A schema-bound security policy comes off while a column it reads changes. No error handler runs when the session is
/// killed or the client goes away, so a deploy ended there left the table without its row filter, and no later deploy
/// put it back. Whatever ends the deploy, the filter is in force afterwards, and nobody reads past it meanwhile.
/// </summary>
[Category("SqlServer")]
[Category("Integration")]
[NonParallelizable]
public class SecurityPolicyColumnChangeTests : ObjectScriptDeployFixture
{
    private const string Policy =
        "CREATE SECURITY POLICY dbo.spc_own_rows ADD FILTER PREDICATE dbo.fn_spc_own(amt) ON dbo.spc_secret WITH (STATE = ON, SCHEMABINDING = ON)";

    protected override Platform Platform => Platform.SqlServer;
    protected override string MainDb => FixtureSetup.MainDb;
    protected override string MainConnectionString => TestConnection("master");
    protected override string ConfigPrefix => "SqlServer";
    protected override string ProductName => "SecurityPolicyColumnChangeProduct";

    [SetUp]
    [TearDown]
    public void DropThem()
    {
        Exec("IF OBJECT_ID(N'dbo.spc_own_rows') IS NOT NULL DROP SECURITY POLICY dbo.spc_own_rows");
        Exec("DROP FUNCTION IF EXISTS dbo.fn_spc_own");
        Exec("DROP TABLE IF EXISTS dbo.spc_secret, dbo.spc_held");
        Exec("DROP FUNCTION IF EXISTS dbo.fn_spc_ten");
        Exec("DROP USER IF EXISTS spc_reader");
    }

    private void WriteTables(string type, bool rebuild, string onlineApply = "Off")
    {
        foreach (var table in new[] { "spc_secret", "spc_held" })
            WriteFile("Tables", table + ".json", $$"""
                { "Schema": "[dbo]", "Name": "[{{table}}]", "OnlineApply": "{{onlineApply}}",{{(rebuild ? " \"RebuildPolicy\": { \"Mode\": \"ALWAYS\" }," : "")}}
                  "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false }, { "Name": "[amt]", "DataType": "{{type}}", "Nullable": true } ],
                  "Indexes": [ { "Name": "[pk_{{table}}]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
                """);
    }

    private long PoliciesInForce() => Count("SELECT COUNT(*) FROM sys.security_policies WHERE [name] = 'spc_own_rows' AND is_enabled = 1");
    private string AmountType() => Scalar("SELECT TYPE_NAME(user_type_id) FROM sys.columns WHERE [object_id] = OBJECT_ID('dbo.spc_secret') AND [name] = 'amt'")?.ToString();

    // The filter shows the reader one of the table's two rows.
    private static string RowsTheReaderSees(IDbConnection connection)
    {
        using var command = connection.CreateCommand();
        // A batch of its own: the read waits while it compiles, before a SET beside it would run.
        command.CommandText = "SET LOCK_TIMEOUT 1000";
        command.ExecuteNonQuery();
        command.CommandText = "EXEC ('SELECT CAST(COUNT(*) AS VARCHAR(10)) FROM dbo.spc_secret') AS USER = 'spc_reader'";
        try { return command.ExecuteScalar()?.ToString(); }
        catch (SqlException e) when (e.Number == 1222) { return "waits"; }
    }

    private SqlConnection OpenAnother()
    {
        var connection = (SqlConnection)DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString + ";Pooling=false");
        connection.Open();
        connection.ChangeDatabase(MainDb);
        return connection;
    }

    private void DeployedWithTheFilter(bool rebuild, bool declared)
    {
        WritePackage(declared ? """{ "FolderPath": "SecurityPolicies", "QuenchSlot": "AfterTablesObjects" }""" : "", declared ? ["SecurityPolicies"] : []);
        WriteTables("INT", rebuild);
        Exec("EXEC(N'CREATE FUNCTION dbo.fn_spc_own(@amt BIGINT) RETURNS TABLE WITH SCHEMABINDING AS RETURN SELECT 1 AS ok WHERE @amt = 10')");
        if (declared) WriteFile("SecurityPolicies", "dbo.spc_own_rows.sql", $"IF OBJECT_ID(N'dbo.spc_own_rows') IS NULL EXEC(N'{Policy}')");
        Deploy();
        if (!declared) Exec(Policy);
        Exec("INSERT dbo.spc_secret VALUES (1, 10), (2, 20)");
        Exec("CREATE USER spc_reader WITHOUT LOGIN; GRANT SELECT ON dbo.spc_secret TO spc_reader");
        Assert.That(PoliciesInForce(), Is.EqualTo(1), "setup: the filter is in force");
        WriteTables("BIGINT", rebuild);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AFilteredColumnMadeComputed_KeepsTheFilterInForce(bool functionComesLater)
    {
        DeployedWithTheFilter(false, false);
        if (functionComesLater)
        {
            WritePackage("""{ "FolderPath": "Between", "QuenchSlot": "BetweenTablesAndKeys" }""", "Between");
            WriteFile("Between", "ten.sql", "CREATE OR ALTER FUNCTION dbo.fn_spc_ten(@n INT) RETURNS BIGINT WITH SCHEMABINDING AS BEGIN RETURN @n * 10 END");
        }
        WriteFile("Tables", "spc_secret.json", $$"""
            { "Schema": "[dbo]", "Name": "[spc_secret]",
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false },
                           { "Name": "[amt]", "DataType": "BIGINT", "Nullable": true, "ComputedExpression": "{{(functionComesLater ? "[dbo].[fn_spc_ten]([id])" : "[id]*(10)")}}" } ],
              "Indexes": [ { "Name": "[pk_spc_secret]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
            """);

        Deploy();

        using var reader = OpenAnother();
        Assert.Multiple(() =>
        {
            Assert.That(Count("SELECT COUNT(*) FROM sys.computed_columns WHERE [object_id] = OBJECT_ID('dbo.spc_secret')"), Is.EqualTo(1));
            Assert.That(PoliciesInForce(), Is.EqualTo(1));
            Assert.That(RowsTheReaderSees(reader), Is.EqualTo("1"), "the filter still hides the other row");
        });
    }

    // The policy cannot be created again over a column that is gone.
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public void AFilteredColumnRemovedFromThePackage_StopsTheDeployByName(bool whatIf, bool columnsStay)
    {
        DeployedWithTheFilter(false, false);
        WriteFile("Tables", "spc_secret.json", """
            { "Schema": "[dbo]", "Name": "[spc_secret]",
              "Columns": [ { "Name": "[id]", "DataType": "INT", "Nullable": false } ],
              "Indexes": [ { "Name": "[pk_spc_secret]", "PrimaryKey": true, "Unique": true, "Clustered": true, "IndexColumns": "[id]" } ] }
            """);

        var run = Deploy(whatIf: whatIf, keepColumns: columnsStay, expectSuccess: columnsStay);

        Assert.Multiple(() =>
        {
            if (!columnsStay) Assert.That(run.Failure?.Error ?? "", Does.Contain("security policy [dbo].[spc_own_rows]").And.Contain("[dbo].[spc_secret].[amt]"));
            Assert.That(run.Log, Has.None.Contains("Drop security policy"), "nothing was dropped");
            Assert.That(AmountType(), Is.EqualTo("int"));
            Assert.That(PoliciesInForce(), Is.EqualTo(1));
        });
    }

    // The table is held while its filter is off, so its change is not an online one, and Require must not make it.
    [TestCase("Prefer", "bigint")]
    [TestCase("Require", "int")]
    public void AnOnlineChangeOfTheFilteredColumn_IsNotCalledOnline(string onlineApply, string typeAfterwards)
    {
        DeployedWithTheFilter(false, false);
        WriteTables("BIGINT", false, onlineApply);

        var run = Deploy(expectSuccess: onlineApply == "Prefer");

        Assert.Multiple(() =>
        {
            Assert.That(run.Log, Has.Some.Contains("a security policy over a changing column comes off and back in the same transaction"), string.Join(" | ", run.Log));
            Assert.That(run.Log, Has.None.Contains("off while the columns change"), "the tables are held, so nothing can be read meanwhile");
            Assert.That(AmountType(), Is.EqualTo(typeAfterwards));
            Assert.That(PoliciesInForce(), Is.EqualTo(1));
        });
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    public void ADeployKilledWhileTheFilteredColumnChanges_LeavesTheFilterInForce(bool rebuild, bool declared)
    {
        DeployedWithTheFilter(rebuild, declared);
        using var holder = OpenAnother();
        using var watcher = OpenAnother();
        using var hold = holder.BeginTransaction();
        using (var command = holder.CreateCommand())
        {
            command.Transaction = hold;
            command.CommandText = "SELECT COUNT(*) FROM dbo.spc_held WITH (HOLDLOCK, TABLOCK)";
            command.ExecuteScalar();
        }

        // The other table's change waits for the holder, with the filter off.
        var deploy = StartHoldingTheDeployLock(() => Deploy(expectSuccess: false));
        using var find = watcher.CreateCommand();
        find.CommandText = $"SELECT TOP 1 session_id FROM sys.dm_exec_requests WHERE blocking_session_id = {holder.ServerProcessId}";
        object waiting = null;
        for (var sw = Stopwatch.StartNew(); waiting == null && !deploy.IsCompleted && sw.Elapsed < TimeSpan.FromSeconds(90); Thread.Sleep(100))
            waiting = find.ExecuteScalar();
        var seenMeanwhile = waiting == null ? null : RowsTheReaderSees(watcher);
        if (waiting != null) ServerSession.End(find, Platform, Convert.ToInt64(waiting));
        var run = deploy.GetAwaiter().GetResult();
        hold.Rollback();

        var log = string.Join(" | ", run.Log);
        Assert.That(waiting, Is.Not.Null, "setup: the deploy waited for the other table: " + log);
        Assert.That(run.Failure, Is.Not.Null, "setup: the deploy was stopped: " + log);
        Assert.Multiple(() =>
        {
            Assert.That(seenMeanwhile, Is.EqualTo("waits").Or.EqualTo("1"), "while the deploy ran, the reader saw rows the filter hides");
            Assert.That(PoliciesInForce(), Is.EqualTo(1), "the filter is in force after the stopped deploy");
            Assert.That(RowsTheReaderSees(Connection), Is.EqualTo("1"));
            Assert.That(AmountType(), Is.EqualTo("int"), "the column change went back with it");
        });

        Deploy();

        Assert.Multiple(() =>
        {
            Assert.That(AmountType(), Is.EqualTo("bigint"), "the next deploy makes the change");
            Assert.That(PoliciesInForce(), Is.EqualTo(1));
            Assert.That(RowsTheReaderSees(Connection), Is.EqualTo("1"));
        });
    }
}
