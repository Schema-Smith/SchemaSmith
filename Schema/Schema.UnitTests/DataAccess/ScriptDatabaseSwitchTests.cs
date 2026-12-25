// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.DataAccess;
using Schema.Domain;

namespace Schema.UnitTests.DataAccess;

public class ScriptDatabaseSwitchTests
{
    [TestCase("USE other;")]
    [TestCase("use other")]
    [TestCase("USE\tother;")]
    [TestCase("USE\r\nother;")]
    [TestCase("USE`other`;")]
    [TestCase("USE[other];")]
    [TestCase("USE\"other\";")]
    [TestCase("SELECT 1;\nUSE`other`;")]
    // A comment straight after USE: every engine here reads the first two as a switch, MySQL and MariaDB the third as well.
    [TestCase("USE/*the other one*/other;")]
    [TestCase("USE-- the other one\nother;")]
    [TestCase("USE#the other one\nother;")]
    public void AScriptThatMaySwitchDatabase_IsSeen_OnEveryEngineThatCanSwitch(string batch)
    {
        foreach (var platform in new[] { Platform.SqlServer, Platform.MySQL, Platform.MariaDb })
            Assert.That(ScriptDatabaseSwitch.MayChangeDatabase(batch, platform), Is.True, $"{platform}: {batch}");
    }

    [TestCase("SELECT 1;")]
    [TestCase("SELECT reused FROM t;")]
    [TestCase("SELECT * FROM house_cause;")]
    public void AScriptWithNoSwitch_IsNotSeenAsOne(string batch)
    {
        foreach (var platform in new[] { Platform.SqlServer, Platform.MySQL, Platform.MariaDb, Platform.PostgreSQL })
            Assert.That(ScriptDatabaseSwitch.MayChangeDatabase(batch, platform), Is.False, $"{platform}: {batch}");
    }

    // PostgreSQL keeps exactly the check it had: "USE " with a space, anywhere.
    [TestCase("USE other;", true)]
    [TestCase("-- Use a plain select here.\nSELECT 1;", true)]
    [TestCase("USE\tother;", false)]
    [TestCase("USE`other`;", false)]
    [TestCase("USE[other];", false)]
    public void OnPostgreSql_TheCheckIsUnchanged(string batch, bool expected)
    {
        Assert.That(ScriptDatabaseSwitch.MayChangeDatabase(batch, Platform.PostgreSQL), Is.EqualTo(expected));
    }
}
