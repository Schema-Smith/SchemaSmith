// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using NUnit.Framework;

namespace SchemaQuench.IntegrationTests.Shared;

/// <summary>
/// One work unit of a deploy must not inherit the session another left behind. A script may change its session
/// (foreign_key_checks, a user variable); on MySQL and MariaDB the connection then goes back to the
/// driver's pool, and with ConnectionReset=False the driver hands that session to the next unit as it was.
/// </summary>
public abstract class PooledSessionMySqlFamilySharedTests : ObjectScriptDeployFixture
{
    protected override string ProductName => "PooledSession";

    private const string Observed = "pooled_observed";
    private const string Folders = """{ "FolderPath": "Before", "QuenchSlot": "Before" }""";

    protected abstract Dictionary<string, string> Settings { get; }

    [SetUp]
    [TearDown]
    public void DropTheObservations() => Exec($"DROP TABLE IF EXISTS `{MainDb}`.`{Observed}`");

    [Test]
    public void AUnit_StartsWithAFreshSession_WhateverTheLastUnitsScriptsLeftOnIt()
    {
        Exec($"CREATE TABLE `{MainDb}`.`{Observed}` (unit VARCHAR(10) NOT NULL, session BIGINT NOT NULL, state VARCHAR(100) NOT NULL)");

        WritePackage(Folders, "Before");
        WriteFile("Before", "leave state.sql",
            $"SET SESSION foreign_key_checks = 0; SET @pooled_marker = 'first unit'; INSERT INTO `{MainDb}`.`{Observed}` VALUES ('first', CONNECTION_ID(), '');");
        Deploy(settings: Settings);

        WritePackage(Folders, "Before");
        WriteFile("Before", "observe state.sql",
            $"INSERT INTO `{MainDb}`.`{Observed}` SELECT 'second', CONNECTION_ID(), CONCAT('foreign_key_checks=', CASE WHEN CAST(@@SESSION.foreign_key_checks AS CHAR) IN ('1', 'ON') THEN 'on' ELSE 'off' END, ' marker=', COALESCE(@pooled_marker, '(none)'));");
        Deploy(settings: Settings);

        // The reset keeps the server session, so the same id proves the second unit was handed the first unit's session;
        // without that the fresh state below would hold whatever the fix did.
        Assert.That(Scalar($"SELECT COUNT(DISTINCT session) FROM `{MainDb}`.`{Observed}`"), Is.EqualTo(1L),
            "Precondition: the second unit's script ran on the pooled session the first unit's script used");
        Assert.That(Scalar($"SELECT state FROM `{MainDb}`.`{Observed}` WHERE unit = 'second'"), Is.EqualTo("foreign_key_checks=on marker=(none)"),
            "the second unit ran on the session the first unit's script left");
    }
}
