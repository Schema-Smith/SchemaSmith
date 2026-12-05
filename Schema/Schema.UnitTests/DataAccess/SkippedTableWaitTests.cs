// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using NUnit.Framework;
using Schema.DataAccess;

namespace Schema.UnitTests.DataAccess;

[TestFixture]
public class SkippedTableWaitTests
{
    private const string Suffix = "' was skipped since its definition is being modified by concurrent DDL statement";

    [TestCase("appdb", "Client")]
    [TestCase("app'db", "Cli'ent")]
    [TestCase("app.db", "a'.'b")]
    [TestCase("appdb", "`tick`")]
    [TestCase("appdb", "Tablo_表")]
    public void TheServersMessage_NamesTheTable_KnowingTheTargetDatabase(string database, string table)
    {
        var found = SkippedTableWait.ParseMessage($"Table '{database}'.'{table}{Suffix}", database);
        Assert.That(found, Is.EqualTo(new SkippedTable(database, table)));
    }

    [Test]
    public void TheServersMessage_ForAnotherDatabase_SplitsAtTheFirstSeparator()
    {
        Assert.That(SkippedTableWait.ParseMessage($"Table 'other'.'t{Suffix}", "appdb"), Is.EqualTo(new SkippedTable("other", "t")));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("Lock wait timeout exceeded; try restarting transaction")]
    [TestCase("Table 'a'.'b' doesn't exist")]
    public void AMessageThatNamesNoSkippedTable_GivesNone(string message)
    {
        Assert.That(SkippedTableWait.ParseMessage(message, "a"), Is.Null);
    }

    [TestCase("Client", "`Client`")]
    [TestCase("we`ird", "`we``ird`")]
    [TestCase("a.b", "`a.b`")]
    [TestCase("it's", "`it's`")]
    public void AnIdentifier_IsQuotedSoAnyNameReadsAsOne(string name, string quoted)
    {
        Assert.That(SkippedTableWait.QuoteIdentifier(name), Is.EqualTo(quoted));
    }

    [Test]
    public void ATable_IsQualifiedWithBothPartsQuoted()
    {
        Assert.That(new SkippedTable("app`db", "x.y").Qualified, Is.EqualTo("`app``db`.`x.y`"));
    }
}
