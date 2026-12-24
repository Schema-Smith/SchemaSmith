// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;
using Schema.Utility;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A whole deploy while another session's DDL holds a declared table. On MariaDB and MySQL 5.7 the deploy's catalog reads
/// skip the held table; the deploy waits for it, says so, records the wait, and goes on once the DDL ends, with no retry
/// spent and nothing read as missing. MySQL 8.0 reads through the lock and simply waits.
/// </summary>
[NonParallelizable]
public abstract class SkippedTableDeploySharedTests : ObjectScriptDeployFixture
{
    private string Table => "sk_t";
    private string Partner => "sk_t_zPartner";

    private string TableJson(string noteType) => $$"""
        { "Name": "{{Table}}", "Columns": [ { "Name": "id", "DataType": "int", "Nullable": false }, { "Name": "note", "DataType": "{{noteType}}", "Nullable": true } ],
          "Indexes": [ { "Name": "PRIMARY", "PrimaryKey": true, "Unique": true, "IndexColumns": "id" } ] }
        """;

    [SetUp]
    public void TheTableAndItsPartner()
    {
        DropThem();
        Exec($"CREATE TABLE `{MainDb}`.`{Partner}` (id INT PRIMARY KEY)");
        WritePackage("");
        WriteFile("Tables", Table + ".json", TableJson("varchar(20)"));
        Deploy();
    }

    [TearDown]
    public void DropThem()
    {
        Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Table}`, `{MainDb}`.`{Table}_h`, `{MainDb}`.`{Partner}`, `{MainDb}`.`{Partner}_h`");
    }

    private IDbConnection Open()
    {
        var connection = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        connection.Open();
        return connection;
    }

    private bool SkipsUnderDdl =>
        Platform == Platform.MariaDb || (Scalar("SELECT VERSION()")?.ToString() ?? "").StartsWith("5.", StringComparison.Ordinal);

    private bool SaysItWaits(object message) =>
        message?.ToString()?.Contains($"{Table} is being changed by another session; waiting", StringComparison.Ordinal) == true;

    [Test]
    public void ADeployWhileAnotherSessionsDdlHoldsADeclaredTable_WaitsForIt_SaysSo_AndGoesOn()
    {
        WriteFile("Tables", Table + ".json", TableJson("varchar(50)"));
        DeployResult result;
        bool held;
        using (var hold = new MetadataLockHold(Open, MainDb, Table, Partner))
        {
            held = hold.IsHeld();
            // The hold lasts until the deploy has met the held table: it says it waits for it, or, where no read skips it
            // (MySQL 8.0), it waits on the lock or finishes.
            var announced = SkipsUnderDdl;
            using var saidItWaits = new ManualResetEventSlim();
            var deploy = StartHoldingTheDeployLock(() => Deploy(expectSuccess: false, settings: new System.Collections.Generic.Dictionary<string, string> { ["Target:ContentionRetryAttempts"] = "2" },
                configure: _ => LogFactory.GetLogger("ProgressLog").When(l => l.Info(Arg.Is<object>(m => SaysItWaits(m)))).Do(_ => saidItWaits.Set())));
            var met = SpinWait.SpinUntil(() => saidItWaits.Wait(100) || deploy.IsCompleted || (!announced && hold.AnotherSessionWaitsOnALock()), TimeSpan.FromMinutes(2));
            hold.Dispose();
            Assert.That(met, Is.True, "the deploy neither met the held table nor finished in two minutes");
            Assert.That(deploy.Wait(TimeSpan.FromMinutes(3)), Is.True, "the deploy did not finish once the DDL ended");
            result = deploy.Result;
        }

        var waitLines = result.Log.Where(l => SaysItWaits(l)).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(held, Is.True, "the RENAME did not hold its lock; the test proved nothing");
            Assert.That(result.Failure?.Error, Is.Null, "the deploy failed instead of waiting out the held table");
            Assert.That(Scalar($"SELECT CHARACTER_MAXIMUM_LENGTH FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = '{MainDb}' AND TABLE_NAME = '{Table}' AND COLUMN_NAME = 'note'")?.ToString(),
                Is.EqualTo("50"), "the change landed once the DDL ended");
            if (SkipsUnderDdl)
            {
                Assert.That(waitLines, Is.Not.Empty, "the wait for the held table was not said");
                Assert.That(result.LockWaits?.Any(w => w.Outcome == "succeeded") ?? false, Is.True, "the wait was not recorded");
                Assert.That(result.Log.Where(l => l != null && l.Contains("retrying (attempt")), Is.Empty, "waiting out a held table spent a contention retry");
            }
        });
    }
}
