// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Data;
using System.Linq;
using NSubstitute;
using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;

namespace Schema.UnitTests.DataAccess;

/// <summary>
/// The deploy lock only excludes a second caller that names it identically. SchemaQuench and an in-process caller each
/// build the name from this type, so a change to the key, the hash or the statements that fold in the database lets an
/// older caller and a newer one run at once. These literals are the contract: changing one is a breaking change for every
/// caller, not a refactor.
/// </summary>
[TestFixture]
public class DeployLockContractTests
{
    [Test]
    public void TheKey_IsProductTemplateAndSchema_WithAnEmptySchemaForNone()
    {
        Assert.Multiple(() =>
        {
            Assert.That(DeployLock.Key("Orders", "Main", "sales"), Is.EqualTo("Orders|Main|sales"));
            Assert.That(DeployLock.Key("Orders", "Main", null), Is.EqualTo("Orders|Main|"));
        });
    }

    [Test]
    public void TheLockName_IsTheFirst32HexOfTheKeysSha256()
    {
        Assert.Multiple(() =>
        {
            Assert.That(DeployLock.LockName("Orders|Main|sales"), Is.EqualTo("SchemaSmith_Deploy:E5579275F55510B8192DB8D2BE7BF5D2"));
            Assert.That(DeployLock.LockName("Orders|Main|"), Is.EqualTo("SchemaSmith_Deploy:2CE1103A085B5F26A62418996620FE1B"));
        });
    }

    private const string Name = "SchemaSmith_Deploy:E5579275F55510B8192DB8D2BE7BF5D2";
    // PostgreSQL's work lock, held shared by every working session of a deploy.
    private const string Work = "hashtext(current_database() || ':" + Name + ":work')";
    // MySQL and MariaDB: the named lock as every caller folds in the database. Lower-cased only where the server folds names
    // (lower_case_table_names 1 or 2), where two spellings are one database; elsewhere they are two, and each has its own lock.
    private const string Database = "IF(@@lower_case_table_names = 0, DATABASE(), LOWER(DATABASE()))";
    private const string MySqlName = "CONCAT('SSD_', LEFT(SHA2(CONCAT(" + Database + ", ':', '" + Name + "'), 256), 32))";

    [TestCase(Platform.SqlServer, "DECLARE @r INT, @w INT; EXEC @r = sp_getapplock @Resource = N'" + Name + "', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0; "
                                   + "IF @r >= 0 BEGIN EXEC @w = sp_getapplock @Resource = N'" + Name + ":work', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0; "
                                  + "IF @w >= 0 BEGIN EXEC sp_releaseapplock @Resource = N'" + Name + ":work', @LockOwner = 'Session'; "
                                  + "EXEC @w = sp_getapplock @Resource = N'" + Name + ":work', @LockMode = 'Shared', @LockOwner = 'Session', @LockTimeout = 0; END "
                                  + "ELSE BEGIN EXEC sp_releaseapplock @Resource = N'" + Name + "', @LockOwner = 'Session'; SET @r = -1; END END; SELECT @r;", 0)]
    [TestCase(Platform.PostgreSQL, "SELECT CASE WHEN pg_try_advisory_lock(hashtext(current_database() || ':" + Name + "')) THEN "
                                   + "CASE WHEN pg_try_advisory_lock(" + Work + ") THEN "
                                   + "CASE WHEN pg_advisory_unlock(" + Work + ") THEN pg_try_advisory_lock_shared(" + Work + ") ELSE false END "
                                   + "WHEN pg_advisory_unlock(hashtext(current_database() || ':" + Name + "')) THEN false ELSE false END ELSE false END", true)]
    [TestCase(Platform.MySQL, "SELECT IF(IS_USED_LOCK(" + MySqlName + ") <=> CONNECTION_ID(), 1, GET_LOCK(" + MySqlName + ", 0))", 1L)]
    [TestCase(Platform.MariaDb, "SELECT IF(IS_USED_LOCK(" + MySqlName + ") <=> CONNECTION_ID(), 1, GET_LOCK(" + MySqlName + ", 0))", 1L)]
    public void TheAcquireStatement_FoldsInTheDatabaseTheSameWayOnEverySide(Platform platform, string expected, object free)
    {
        var command = Substitute.For<IDbCommand>();
        command.ExecuteScalar().Returns(free);

        var acquired = DeployLock.TryAcquire(command, platform, "Orders|Main|sales");

        Assert.Multiple(() =>
        {
            Assert.That(command.CommandText, Is.EqualTo(expected));
            Assert.That(acquired, Is.True);
        });
    }

    [TestCase(Platform.SqlServer, "IF APPLOCK_MODE('public', N'" + Name + "', 'Session') <> 'NoLock' EXEC sp_releaseapplock @Resource = N'" + Name + "', @LockOwner = 'Session'; "
                                  + "IF APPLOCK_MODE('public', N'" + Name + ":work', 'Session') <> 'NoLock' EXEC sp_releaseapplock @Resource = N'" + Name + ":work', @LockOwner = 'Session';")]
    [TestCase(Platform.PostgreSQL, "SELECT pg_advisory_unlock(hashtext(current_database() || ':" + Name + "')), pg_advisory_unlock_shared(" + Work + ")")]
    [TestCase(Platform.MySQL, "SELECT RELEASE_LOCK(" + MySqlName + ")")]
    public void TheReleaseStatement_NamesTheSameLock(Platform platform, string expected)
    {
        var command = Substitute.For<IDbCommand>();

        DeployLock.Release(command, platform, "Orders|Main|sales");

        Assert.That(command.CommandText, Is.EqualTo(expected));
    }

    // Every statement that names the MySQL and MariaDB lock names it the same way: one that folded the database differently
    // would release, test or report a lock no deploy holds.
    [TestCase(Platform.MySQL)]
    [TestCase(Platform.MariaDb)]
    public void EveryStatementNamingTheLock_FoldsTheDatabaseOnlyWhereTheServerFoldsNames(Platform platform)
    {
        var statements = new System.Collections.Generic.List<string>();
        var command = Substitute.For<IDbCommand>();
        command.CommandText = Arg.Do<string>(statements.Add);
        command.Parameters.Returns(Substitute.For<IDataParameterCollection>());
        command.ExecuteScalar().Returns(0L);
        command.ExecuteReader().Returns(_ => new DataTable().CreateDataReader());

        DeployLock.TryAcquire(command, platform, "Orders|Main|sales");
        DeployLock.Release(command, platform, "Orders|Main|sales");
        DeployLock.HolderSession(command, platform, "Orders|Main|sales");
        DeployLock.StillHeld(command, platform, "Orders|Main|sales");
        DeployLock.LockHolder(command, platform, "Orders|Main|sales");

        var naming = statements.Where(t => t.Contains("SSD_", System.StringComparison.Ordinal)).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(naming, Has.Count.EqualTo(5), "setup: each of the five statements names the lock");
            Assert.That(naming, Has.All.Contains(MySqlName));
            Assert.That(naming, Has.None.Contains("CONCAT(DATABASE()"), "a statement names the lock by the database's spelling");
        });
    }

    [TestCase(Platform.SqlServer, "KILL 57;")]
    [TestCase(Platform.PostgreSQL, "SELECT pg_terminate_backend(57);")]
    [TestCase(Platform.MySQL, "KILL 57;")]
    [TestCase(Platform.MariaDb, "KILL 57;")]
    public void TheHolder_IsNamedWithTheStatementThatEndsIt(Platform platform, string endIt)
    {
        var text = DeployLock.HolderDescription(platform.GetBasePlatform(), 57, "deployer", "10.0.0.5", 125);

        Assert.That(text, Is.EqualTo("The lock is held by session 57, deployer from 10.0.0.5, in its current state for 125 s. If no deploy of this product is "
                                     + "running, that session is left over from one that was stopped while it waited. If it has already been ended, the lock clears by itself once "
                                     + "the server has finished ending it; if not, ending it releases the lock: " + endIt));
    }

    [Test]
    public void AHolderTheAccountCannotSee_IsNamedByItsIdAlone()
    {
        Assert.That(DeployLock.HolderDescription(Platform.MySQL, 57, null, null, null),
            Does.StartWith("The lock is held by session 57. If no deploy").And.EndWith("KILL 57;"));
    }

    [Test]
    public void TheRefusal_CarriesTheHoldersSession_OnlyWhenKnown()
    {
        Assert.Multiple(() =>
        {
            Assert.That(DeployLock.RefusalMessage("Db", "Orders", "Main", null, null, "The lock is held by session 57."), Does.EndWith("run one at a time. The lock is held by session 57."));
            Assert.That(DeployLock.RefusalMessage("Db", "Orders", "Main", null, null), Does.EndWith("run one at a time."));
        });
    }

    [TestCase(Platform.PostgreSQL, "SELECT pg_advisory_lock_shared(" + Work + ")", "SELECT pg_advisory_unlock_shared(" + Work + ")")]
    [TestCase(Platform.SqlServer, "DECLARE @w INT; EXEC @w = sp_getapplock @Resource = N'" + Name + ":work', @LockMode = 'Shared', @LockOwner = 'Session', @LockTimeout = 0; "
                                  + "IF @w < 0 RAISERROR('The deploy''s work lock could not be joined', 16, 1);",
              "IF APPLOCK_MODE('public', N'" + Name + ":work', 'Session') <> 'NoLock' EXEC sp_releaseapplock @Resource = N'" + Name + ":work', @LockOwner = 'Session';")]
    [TestCase(Platform.MySQL, null, null)]
    public void TheWorkLock_IsHeldOnSqlServerAndPostgreSql_NotOnTheMySqlFamily(Platform platform, string join, string leave)
    {
        var joining = Substitute.For<IDbCommand>();
        var leaving = Substitute.For<IDbCommand>();

        DeployLock.JoinWork(joining, platform, "Orders|Main|sales");
        DeployLock.LeaveWork(leaving, platform, "Orders|Main|sales");

        Assert.Multiple(() =>
        {
            Assert.That(join == null ? joining.ReceivedCalls() : null, join == null ? Is.Empty : Is.Null, "a statement was sent on an engine with no work lock");
            if (join != null) Assert.That(joining.CommandText, Is.EqualTo(join));
            if (leave != null) Assert.That(leaving.CommandText, Is.EqualTo(leave));
        });
    }

    [TestCase(Platform.SqlServer, -1)]
    [TestCase(Platform.PostgreSQL, false)]
    [TestCase(Platform.MySQL, 0L)]
    public void AHeldLock_IsNotAcquired(Platform platform, object held)
    {
        var command = Substitute.For<IDbCommand>();
        command.ExecuteScalar().Returns(held);

        Assert.That(DeployLock.TryAcquire(command, platform, "Orders|Main|sales"), Is.False);
    }
}
