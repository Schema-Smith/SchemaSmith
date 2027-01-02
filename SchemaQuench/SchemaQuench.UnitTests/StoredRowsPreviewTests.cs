// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

using System.Data;
using NSubstitute;
using NUnit.Framework;
using Schema.Domain;

namespace SchemaQuench.UnitTests;

[TestFixture]
public class StoredRowsPreviewTests
{
    [Test]
    public void APreviewWithNothingToAddOrChange_SendsNoStatement()
    {
        var command = Substitute.For<IDbCommand>();
        ChangeAuditRow[] audit = [new("table", "dbo.T", "unchanged"), new("index", "dbo.T.Old", "wouldDrop"), new("table", "dbo.New", "wouldCreate")];

        var findings = new StoredRowsPreview(Platform.SqlServer, command, "Main", audit, (_, _) => false).Run();

        Assert.That(findings, Is.Empty);
        Assert.That(command.ReceivedCalls(), Is.Empty);
    }

    [TestCase("10.2.44-MariaDB", true)]
    [TestCase("10.3.39-MariaDB-1:10.3.39+maria~ubu2004", true)]
    [TestCase("10.6.8-MariaDB", true)]
    [TestCase("10.4.34-MariaDB", false)]
    [TestCase("10.5.29-MariaDB-ubu2004", false)]
    [TestCase("10.6.20-MariaDB", false)]
    [TestCase("11.4.2-MariaDB", false)]
    [TestCase("13.1.2-MariaDB", false)]
    [TestCase("10.4.10-MariaDB", null)]
    [TestCase("10.6.12-MariaDB", null)]
    [TestCase("10.11.5-MariaDB", null)]
    [TestCase("not a version", null)]
    public void WhatMariaDbDoesWithAutoIncrementUnderAForeignKey_IsSaidOnlyWhereItIsKnown(string version, bool? refuses) =>
        Assert.That(StoredRowsPreview.MariaDbKeepsAutoIncrementUnderAForeignKey(version), Is.EqualTo(refuses));

    [TestCase("int(11)", "TINYINT UNSIGNED", "ROUND(CAST(`a` AS DECIMAL(65,10))) < 0 OR ROUND(CAST(`a` AS DECIMAL(65,10))) > 255")]
    [TestCase("bigint(20)", "INT", "ROUND(CAST(`a` AS DECIMAL(65,10))) < -2147483648 OR ROUND(CAST(`a` AS DECIMAL(65,10))) > 2147483647")]
    [TestCase("int(11)", "BIGINT UNSIGNED", "ROUND(CAST(`a` AS DECIMAL(65,10))) < 0 OR ROUND(CAST(`a` AS DECIMAL(65,10))) > 18446744073709551615")]
    [TestCase("decimal(10,2)", "DECIMAL(5,2)", "ABS(ROUND(CAST(`a` AS DECIMAL(65,10)), 2)) >= 1000")]
    [TestCase("text", "varchar(5)", "CHAR_LENGTH(`a`) > 5")]
    [TestCase("int(11)", "date", "CAST(`a` AS DATETIME) IS NULL")]
    [TestCase("int(11)", "TEXT", null)]
    [TestCase("json", "INT", null)]
    public void TheValuesAStrictMySqlRefuses_AreStatedForTheTypesWithARule(string from, string to, string misfit) =>
        Assert.That(StoredRowsPreview.MySqlMisfit(from, to, "`a`"), Is.EqualTo(misfit));
}
