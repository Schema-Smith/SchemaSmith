// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Data;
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

    [TestCase(Platform.SqlServer, "DECLARE @r INT; EXEC @r = sp_getapplock @Resource = N'" + Name + "', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0; SELECT @r;", 0)]
    [TestCase(Platform.PostgreSQL, "SELECT pg_try_advisory_lock(hashtext(current_database() || ':" + Name + "'))", true)]
    [TestCase(Platform.MySQL, "SELECT GET_LOCK(CONCAT('SSD_', LEFT(SHA2(CONCAT(DATABASE(), ':', '" + Name + "'), 256), 32)), 0)", 1L)]
    [TestCase(Platform.MariaDb, "SELECT GET_LOCK(CONCAT('SSD_', LEFT(SHA2(CONCAT(DATABASE(), ':', '" + Name + "'), 256), 32)), 0)", 1L)]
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

    [TestCase(Platform.SqlServer, "EXEC sp_releaseapplock @Resource = N'" + Name + "', @LockOwner = 'Session';")]
    [TestCase(Platform.PostgreSQL, "SELECT pg_advisory_unlock(hashtext(current_database() || ':" + Name + "'))")]
    [TestCase(Platform.MySQL, "SELECT RELEASE_LOCK(CONCAT('SSD_', LEFT(SHA2(CONCAT(DATABASE(), ':', '" + Name + "'), 256), 32)))")]
    public void TheReleaseStatement_NamesTheSameLock(Platform platform, string expected)
    {
        var command = Substitute.For<IDbCommand>();

        DeployLock.Release(command, platform, "Orders|Main|sales");

        Assert.That(command.CommandText, Is.EqualTo(expected));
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
