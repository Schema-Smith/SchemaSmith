// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Collections.Generic;
using System.Data;
using System.Linq;
using NSubstitute;
using NUnit.Framework;
using Schema.Domain;

namespace SchemaQuench.UnitTests;

[TestFixture]
public class RunOnceRecordsTests
{
    [TestCase("Migs/Fix.sql", "Migs/Fix.sql", "Migs/Fix.sql", "Migs/Fix.sql", TestName = "{m}(its own spelling)")]
    [TestCase("Migs/fix.sql", "Migs/Fix.sql", "Migs/fix.sql", "Migs/Fix.sql", TestName = "{m}(respelled)")]
    [TestCase("Migs/fix.sql", "Migs/Fix.sql|Migs/fix.sql", "Migs/fix.sql", "Migs/fix.sql", TestName = "{m}(its own before a respelled one)")]
    [TestCase("Migs/fix.sql", "Migs/Fix.sql", "Migs/fix.sql|Migs/Fix.sql", null, TestName = "{m}(another script has the record's spelling)")]
    [TestCase("Migs/fix2.sql", "Migs/Fix.sql", "Migs/fix2.sql", null, TestName = "{m}(another name)")]
    public void TheRecordOfAScript(string path, string recorded, string package, string expected) =>
        Assert.That(RunOnceRecords.For(path, recorded.Split('|'), package.Split('|').ToHashSet()), Is.EqualTo(expected));

    [Test]
    public void PathsNoServerReadsAsOne_AskItNothing([Values(Platform.SqlServer, Platform.PostgreSQL, Platform.MySQL, Platform.MariaDb)] Platform platform)
    {
        var command = Substitute.For<IDbCommand>();
        Assert.That(RunOnceRecords.OneRecordForTwo(command, platform, ["Migs/a.sql", "Migs/b.sql"]), Is.Empty);
        command.DidNotReceive().ExecuteScalar();
    }

    // The unique key there covers the first 200 characters of the path, so a difference after them is lost.
    [TestCase(Platform.MySQL, 1)]
    [TestCase(Platform.MariaDb, 1)]
    [TestCase(Platform.SqlServer, 0)]
    public void PathsThatPartAfterTheKeysLength_AreOneRecordOnMySqlAndMariaDb(Platform platform, int expected)
    {
        var command = Substitute.For<IDbCommand>();
        command.ExecuteScalar().Returns("utf8mb4_bin", 1);
        var shared = "Migs/" + new string('x', RunOnceRecords.MySqlKeyLength);

        var pairs = RunOnceRecords.OneRecordForTwo(command, platform, new List<string> { shared + "1.sql", shared + "2.sql" });

        Assert.That(pairs, Has.Count.EqualTo(expected));
    }
}
