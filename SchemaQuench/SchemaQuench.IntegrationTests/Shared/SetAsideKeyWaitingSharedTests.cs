// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System;
using System.Data;
using System.Linq;
using NUnit.Framework;
using Schema.DataAccess;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// A foreign key a table rebuild set aside is left to the deploy that set it aside while that
/// deploy is still running, and the run that leaves it lists it as waiting, with the reason, in its own capture of the
/// change rows (the summary reads it from there). A run that restores a key itself takes the set-aside lock for it and
/// releases it, so no session keeps it once the run is over.
/// </summary>
public abstract class SetAsideKeyWaitingSharedTests : ObjectScriptDeployFixture
{
    protected const string ParentTable = "sa_wait_parent";
    protected const string ChildTable = "sa_wait_child";
    protected const string KeyName = "fk_sa_wait";
    private const string ProductTable = "sa_wait_product";

    protected abstract string ProductTableJson(string table);
    protected abstract string ProductTableFileName(string table);
    protected abstract string CreateParentAndChild { get; }
    protected abstract string DropParentAndChild { get; }
    /// <summary>A record of the key, as a rebuild wrote it. Run on the session of the deploy that is to have set it aside.</summary>
    protected abstract string PlantRecord { get; }
    protected abstract string DeleteRecord { get; }
    /// <summary>Takes the lock a deploy that has set keys aside holds until its foreign-key pass.</summary>
    protected abstract string HoldLock { get; }
    /// <summary>1 when no session holds the set-aside lock in any mode.</summary>
    protected abstract string LockIsFree { get; }
    protected abstract string KeyCount { get; }

    private void Arrange()
    {
        Cleanup();
        Exec(CreateParentAndChild);
        WritePackage("");
        WriteFile("Tables", ProductTableFileName(ProductTable), ProductTableJson(ProductTable));
    }

    private void Cleanup()
    {
        try { Exec(DeleteRecord); } catch (System.Data.Common.DbException) { /* the record table is kindled by the first deploy */ }
        Exec(DropParentAndChild);
    }

    [Test]
    public void AKeyADeployStillRunningSetAside_IsListedAsWaiting_WithTheReason()
    {
        Arrange();
        using var holder = OpenSecondConnection();
        try
        {
            Deploy(); // kindles the record table, so the record can be planted
            using (var cmd = holder.CreateCommand())
            {
                cmd.CommandText = HoldLock;
                cmd.ExecuteNonQuery();
                cmd.CommandText = PlantRecord;
                cmd.ExecuteNonQuery();
            }

            var result = Deploy();

            var waiting = result.Audit.Where(r => r.ObjectType == "foreignKey" && r.ObjectName.Contains(KeyName)).ToList();
            Assert.Multiple(() =>
            {
                Assert.That(waiting.Select(r => r.Action), Is.EqualTo(new[] { "waiting" }), "the key is listed once, as waiting; audit: " + result.DescribeAudit());
                Assert.That(waiting.Select(r => r.Reason), Is.EqualTo(new[] { "setAsideByARunningDeploy" }), "the waiting row carries its reason");
                Assert.That(Count(KeyCount), Is.EqualTo(0), "the key is left to the deploy that set it aside");
            });
        }
        finally
        {
            Cleanup();
            // A pooled session keeps a session lock: release it before the connection goes back to the pool.
            using (var cmd = holder.CreateCommand()) { cmd.CommandText = RebuildSetAsideLock.ReleaseSql(Platform); cmd.ExecuteNonQuery(); }
        }
    }

    [Test]
    public void AKeyTheRunRestoresItself_LeavesTheSetAsideLockFree()
    {
        Arrange();
        try
        {
            Deploy();
            Exec(PlantRecord);

            var result = Deploy();

            Assert.Multiple(() =>
            {
                Assert.That(Count(KeyCount), Is.EqualTo(1), "the key is restored; audit: " + result.DescribeAudit());
                Assert.That(Count(LockIsFree), Is.EqualTo(1), "no session holds the set-aside lock after the run");
            });
        }
        finally
        {
            Cleanup();
        }
    }

    private IDbConnection OpenSecondConnection()
    {
        var conn = DbConnectionFactory.ForPlatform(Platform).GetDbConnection(MainConnectionString);
        conn.Open();
        conn.ChangeDatabase(MainDb);
        return conn;
    }
}
