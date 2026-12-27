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

    // The record's product and template, and whose it is to template "Resume" of product "Shop".
    [TestCase("Shop", "Resume", "mine")]
    [TestCase("Shop", "", "mine")]
    [TestCase("Shop", "resume", "respelled")]
    [TestCase("Shop", "Résumé", "other template")]
    [TestCase("shop", "Resume", "other product")]
    [TestCase("shop", "", "other product")]
    public void WhoseARecordIs(string product, string template, string expected)
    {
        var history = RunOnceHistory.Of([new RunOnceRecord("Migs/a.sql", template, product)], "Shop", "Resume", ["Resume", "Résumé"], true);

        Assert.That(new[] { ("mine", history.Mine), ("respelled", history.MineRespelled), ("other template", history.OtherTemplates), ("other product", history.OtherProducts) }
            .Where(kind => kind.Item2.Count == 1).Select(kind => kind.Item1), Is.EqualTo(new[] { expected }));
        Assert.That(history.Paths, expected is "mine" or "respelled" ? Has.Count.EqualTo(1) : Is.Empty, "only its own records say that a script has run");
    }

    // The template's column holds any name after a kindle; the path's collation may belong to a database that does not.
    [TestCase(Platform.SqlServer, "Latin1_General_CI_AI", "Latin1_General_CI_AI")]
    [TestCase(Platform.MySQL, "utf8mb4_0900_ai_ci", "utf8mb4_0900_ai_ci")]
    [TestCase(Platform.MySQL, "latin1_swedish_ci", "utf8mb4_unicode_ci")]
    [TestCase(Platform.MariaDb, "latin1_general_cs", "utf8mb4_bin")]
    [TestCase(Platform.MariaDb, "latin1_bin", "utf8mb4_bin")]
    public void TemplateNamesAreComparedByTheRulesThePathHas(Platform platform, string path, string expected)
    {
        var command = Substitute.For<IDbCommand>();
        command.ExecuteScalar().Returns(path);
        Assert.That(RunOnceRecords.TemplateNameCollation(command, platform), Is.EqualTo(expected));
    }
}
